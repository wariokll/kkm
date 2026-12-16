using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Retail.BackOffice;

internal readonly record struct ReplayKey(Guid Warehouse, Guid Product);

internal sealed record ReplayLot(long Id, ReplayKey Key, Guid Origin, string OriginKind, long UnitCostKopecks,
    DateOnly? Expiration, long? Parent, string? EgaisForm2, string? ProductionBatch);

internal sealed record LotBalance(ReplayLot Lot, decimal QuantityMilli);

internal sealed class StockProjection
{
    private readonly Dictionary<long,LotBalance> _lots = [];
    internal IReadOnlyDictionary<long,LotBalance> Lots => _lots;
    internal long MovementCount { get; private set; }

    internal void Apply(ReplayLot lot, long quantityMilli)
    {
        if (quantityMilli == 0) throw new InvalidDataException($"В журнале нулевое движение партии {lot.Id}.");
        if (_lots.TryGetValue(lot.Id,out var prior) && prior.Lot != lot)
            throw new InvalidDataException($"В снимке изменились реквизиты партии {lot.Id}.");
        _lots[lot.Id] = new(lot, (prior?.QuantityMilli ?? 0) + quantityMilli);
        MovementCount++;
    }

    internal IReadOnlyDictionary<ReplayKey,decimal> Stock() => _lots.Values.GroupBy(balance => balance.Lot.Key)
        .ToDictionary(group => group.Key, group => group.Sum(balance => balance.QuantityMilli));

    internal string Fingerprint()
    {
        // Canonical record order. Final sums are independent of posting order.
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var row in _lots.Values.OrderBy(row => row.Lot.Id))
        {
            digest.AppendData(JsonSerializer.SerializeToUtf8Bytes(row));
            digest.AppendData("\n"u8);
        }
        return Convert.ToHexStringLower(digest.GetHashAndReset());
    }
}

internal sealed record ReplayIssue(ReplayKey Key, long? Lot, decimal? Replayed, decimal? Source, string Problem);

internal static class StockReplay
{
    internal static async Task<int> RunAsync(string directory, Guid? warehouse, CancellationToken token)
    {
        var replay = new StockProjection();
        var referenceLots = new Dictionary<long,LotBalance>();
        var indexed = new Dictionary<ReplayKey,decimal>();
        await using var db = new NpgsqlConnection(Program.Setting("RetailReports__Connection"));
        await db.OpenAsync(token);
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", db, tx))
            await readOnly.ExecuteNonQueryAsync(token);

        if (warehouse is { } id)
        {
            await using var check = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM inventory_warehouse WHERE id=$1)", db, tx);
            check.Parameters.Add(new NpgsqlParameter { Value = id });
            if (await check.ExecuteScalarAsync(token) is not true) throw new InvalidDataException("Склад не найден.");
        }

        // Load raw signed movements, not balance snapshots. Lot identity, source document and cost are
        // directory records: the movement itself only has document id, lot id and signed quantity.
        await Query("""
            SELECT l.id,l.warehouse_id,l.product_id,l.receipt_id,d.kind,l.unit_cost_kopecks,
                l.expiration_date,l.transferred_from_lot_id,l.egais_form2_id,traced.production_batch_number,
                m.quantity_milli
            FROM inventory_movement m JOIN inventory_lot l ON l.id=m.lot_id
            JOIN inventory_document d ON d.id=l.receipt_id
            LEFT JOIN inventory_marking_receipt_lot traced ON traced.lot_id=l.id
            WHERE $1::uuid IS NULL OR l.warehouse_id=$1
            """, row => replay.Apply(ReadLot(row),row.GetInt64(10)));

        // Compare independently with the SQL-style sum used by GetBalance. Include depleted lots
        // to validate the history and retain their keys, even though GetBalance returns only positive lots.
        await Query("""
            SELECT l.id,l.warehouse_id,l.product_id,l.receipt_id,d.kind,l.unit_cost_kopecks,
                l.expiration_date,l.transferred_from_lot_id,l.egais_form2_id,traced.production_batch_number,
                COALESCE(sum(m.quantity_milli),0)
            FROM inventory_lot l JOIN inventory_document d ON d.id=l.receipt_id
            LEFT JOIN inventory_movement m ON m.lot_id=l.id
            LEFT JOIN inventory_marking_receipt_lot traced ON traced.lot_id=l.id
            WHERE $1::uuid IS NULL OR l.warehouse_id=$1
            GROUP BY l.id,d.id,traced.lot_id
            """, row =>
        {
            var lot = ReadLot(row);
            referenceLots.Add(lot.Id,new(lot,row.GetDecimal(10)));
        });

        // SyncStock is indexed by warehouse/product; its quantity is computed from movements at read time.
        await Query("""
            SELECT c.warehouse_id,c.product_id,COALESCE((
                SELECT sum(m.quantity_milli)
                FROM inventory_lot l JOIN inventory_movement m ON m.lot_id=l.id
                WHERE l.warehouse_id=c.warehouse_id AND l.product_id=c.product_id
            ),0)
            FROM inventory_stock_change c
            WHERE $1::uuid IS NULL OR c.warehouse_id=$1
            """, row => indexed.Add(new(row.GetGuid(0),row.GetGuid(1)),row.GetDecimal(2)));
        await tx.RollbackAsync(token);
        return Write(directory,warehouse,replay,referenceLots,indexed,token);

        async Task Query(string sql, Action<NpgsqlDataReader> visit)
        {
            await using var command = new NpgsqlCommand(sql,db,tx);
            command.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)warehouse ?? DBNull.Value
            });
            await using var rows = await command.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token)) visit(rows);
        }
    }

    private static ReplayLot ReadLot(NpgsqlDataReader row) => new(row.GetInt64(0),
        new(row.GetGuid(1),row.GetGuid(2)),row.GetGuid(3),row.GetString(4),row.GetInt64(5),
        row.IsDBNull(6) ? null : row.GetFieldValue<DateOnly>(6),row.IsDBNull(7) ? null : row.GetInt64(7),
        row.IsDBNull(8) ? null : row.GetString(8),row.IsDBNull(9) ? null : row.GetString(9));

    internal static IReadOnlyList<ReplayIssue> Compare(StockProjection replay,
        IReadOnlyDictionary<long,LotBalance> actual, IReadOnlyDictionary<ReplayKey,decimal> replayedStock,
        IReadOnlyDictionary<ReplayKey,decimal> indexed)
    {
        var issues = new List<ReplayIssue>();
        foreach (var id in replay.Lots.Keys.Concat(actual.Keys).Distinct().Order())
        {
            var expected = replay.Lots.GetValueOrDefault(id);
            var source = actual.GetValueOrDefault(id);
            var key = (expected ?? source)!.Lot.Key;
            if (expected is null)
                issues.Add(new(key,id,null,source!.QuantityMilli,"Партия без движений"));
            else if (source is null)
                issues.Add(new(key,id,expected.QuantityMilli,null,"Нет партии в контрольном срезе"));
            else if (expected != source)
                issues.Add(new(key,id,expected.QuantityMilli,source.QuantityMilli,"У партии отличается сумма или реквизиты"));
            if ((expected?.QuantityMilli ?? 0) < 0 || (source?.QuantityMilli ?? 0) < 0)
                issues.Add(new(key,id,expected?.QuantityMilli,source?.QuantityMilli,"Отрицательный остаток партии"));
            if ((expected?.QuantityMilli ?? 0) > long.MaxValue || (source?.QuantityMilli ?? 0) > long.MaxValue)
                issues.Add(new(key,id,expected?.QuantityMilli,source?.QuantityMilli,"Остаток партии вне диапазона API"));
        }
        foreach (var key in replayedStock.Keys.Concat(indexed.Keys).Distinct().OrderBy(key => key.Warehouse).ThenBy(key => key.Product))
        {
            var expected = replayedStock.TryGetValue(key,out var expectedQuantity);
            var source = indexed.TryGetValue(key,out var sourceQuantity);
            if (!expected)
                issues.Add(new(key,null,null,sourceQuantity,"Лишний ключ в индексе синхронизации"));
            else if (!source)
                issues.Add(new(key,null,expectedQuantity,null,"Нет ключа в индексе синхронизации"));
            else if (expectedQuantity != sourceQuantity)
                issues.Add(new(key,null,expectedQuantity,sourceQuantity,"Суммы по складу и товару отличаются"));
            if (expectedQuantity > long.MaxValue || sourceQuantity > long.MaxValue)
                issues.Add(new(key,null,expectedQuantity,sourceQuantity,"Сумма по товару вне диапазона API"));
        }
        return issues;
    }

    private static int Write(string directory, Guid? warehouse, StockProjection replay,
        IReadOnlyDictionary<long,LotBalance> actual, IReadOnlyDictionary<ReplayKey,decimal> indexed, CancellationToken token)
    {
        var projectedStock = replay.Stock();
        var issues = Compare(replay,actual,projectedStock,indexed);
        var summary = new Sheet("Итог", ["Показатель","Значение"]);
        var lots = new Sheet("Партии", ["UUID склада","UUID товара","Партия","UUID источника","Тип источника",
            "Родительская партия","Себестоимость, ₽","Годен до","ЕГАИС форма 2","Производственная партия","Остаток"]);
        var stock = new Sheet("Остатки", ["UUID склада","UUID товара","Восстановлено","Контроль SyncStock","Разница"]);
        var differences = new Sheet("Расхождения", ["UUID склада","UUID товара","Партия","Восстановлено","Контроль","Причина"]);

        summary.Add("Склад", warehouse?.ToString() ?? "Все склады");
        summary.Add("Движений", replay.MovementCount);
        summary.Add("Партий с движениями", replay.Lots.Count);
        summary.Add("Товарных ключей", projectedStock.Count);
        summary.Add("Нулевых товарных ключей", projectedStock.Values.Count(amount => amount == 0));
        summary.Add("Расхождений", issues.Count);
        summary.Add("SHA-256 проекции", replay.Fingerprint());

        foreach (var row in replay.Lots.Values.OrderBy(row => row.Lot.Id))
        {
            token.ThrowIfCancellationRequested();
            var lot = row.Lot;
            lots.Add(lot.Key.Warehouse,lot.Key.Product,lot.Id.ToString(CultureInfo.InvariantCulture),lot.Origin,lot.OriginKind,
                lot.Parent?.ToString(CultureInfo.InvariantCulture),lot.UnitCostKopecks / 100m,lot.Expiration,lot.EgaisForm2,
                lot.ProductionBatch,row.QuantityMilli / 1000m);
        }

        foreach (var (key,amount) in projectedStock.OrderBy(row => row.Key.Warehouse).ThenBy(row => row.Key.Product))
        {
            var hasMatch = indexed.TryGetValue(key,out var matched);
            stock.Add(key.Warehouse,key.Product,amount / 1000m,hasMatch ? matched / 1000m : null,
                hasMatch ? (amount - matched) / 1000m : null);
        }

        foreach (var issue in issues)
        {
            differences.Add(issue.Key.Warehouse,issue.Key.Product,issue.Lot?.ToString(CultureInfo.InvariantCulture),
                issue.Replayed / 1000m,issue.Source / 1000m,issue.Problem);
        }

        token.ThrowIfCancellationRequested();
        Export.Write(directory,[summary,lots,stock,differences]);
        Console.WriteLine($"Воспроизведено движений {replay.MovementCount}, партий {replay.Lots.Count}; расхождений {issues.Count}.");
        return issues.Count == 0 ? 0 : 3;
    }
}

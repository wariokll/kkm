using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Npgsql;

namespace Retail.BackOffice;

internal sealed record PilotWarehouse(Guid WarehouseId, Guid StoreId, string Store, string Warehouse);
internal sealed record PilotProduct(Guid ProductId, string Product);
internal sealed record PilotLot(long LotId, Guid WarehouseId, Guid ProductId, string Lot);
internal sealed record PilotMapping(int Format, PilotWarehouse[] Warehouses, PilotProduct[] Products, PilotLot[] Lots);
internal readonly record struct PilotKey(string Store, string Warehouse, string Product, string Lot);
internal readonly record struct ObservedPilotLot(long Id, Guid Warehouse, Guid Product, long MovementCount, long QuantityMilli);

internal static partial class PilotActual
{
    internal const string Header = "day,store,warehouse,product,lot,quantity_milli";
    private const int MaxLots = 100_000;
    private const int MaxMappingBytes = 32 * 1024 * 1024;
    private const long MaxMilli = 999_999_999_999_999_999L;
    private static readonly JsonSerializerOptions Input = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
    };
    private static readonly JsonSerializerOptions Receipt = new()
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true };

    internal static async Task<int> RunAsync(string dayText, string zoneName, string mappingPath, string output,
        CancellationToken token)
    {
        try
        {
            if (!DateOnly.TryParseExact(dayText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ||
                !ZoneId().IsMatch(zoneName) || !TimeZoneInfo.TryFindSystemTimeZoneById(zoneName, out var zone))
                throw new InvalidDataException("Укажите дату YYYY-MM-DD и доступный часовой пояс IANA или UTC.");
            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
            if (File.Exists(directory) || Directory.Exists(directory) || !Directory.Exists(Path.GetDirectoryName(directory)))
                throw new InvalidDataException("Укажите новый каталог внутри существующего каталога.");
            var (mapping, mappingSha) = ReadMapping(mappingPath);
            var (captured, found) = await ReadCurrentAsync(day, zone, mapping, token);
            var (rows, missing) = Match(mapping, found);
            token.ThrowIfCancellationRequested();
            Write(directory, dayText, zoneName, captured, mapping, mappingSha, rows, missing, token);
            Console.WriteLine($"Текущий снимок: {rows.Count} строк; не наблюдалось партий: {missing.Count}.");
            return 0;
        }
        catch (InvalidDataException e) { Console.Error.WriteLine(e.Message); }
        catch (NpgsqlException) { Console.Error.WriteLine("Не удалось прочитать текущий снимок. Проверьте доступ к отчётной БД."); }
        catch (OperationCanceledException) { Console.Error.WriteLine("Выгрузка снимка прервана."); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
            JsonException or OverflowException or InvalidOperationException)
        {
            Console.Error.WriteLine("Не удалось выгрузить снимок. Проверьте формат связок, диапазон остатков и новый каталог.");
        }
        return 2;
    }

    private static (PilotMapping, string) ReadMapping(string path)
    {
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length is < 2 or > MaxMappingBytes)
            throw new InvalidDataException("Размер файла связок должен быть не более 32 МиБ.");
        var payload = new byte[checked((int)source.Length)];
        source.ReadExactly(payload);
        if (source.ReadByte() != -1) throw new InvalidDataException("Файл связок изменился при чтении.");
        var mapping = JsonSerializer.Deserialize<PilotMapping>(payload, Input) ??
            throw new InvalidDataException("Нет связок пилота.");
        Validate(mapping);
        return (mapping, Convert.ToHexStringLower(SHA256.HashData(payload)));
    }

    internal static void Validate(PilotMapping map)
    {
        if (map.Format != 1 || map.Warehouses is null || map.Products is null || map.Lots is null ||
            map.Warehouses.Length is < 1 or > 1000 || map.Products.Length > MaxLots || map.Lots.Length > MaxLots ||
            map.Warehouses.Any(w => w is null || w.WarehouseId == Guid.Empty || w.StoreId == Guid.Empty ||
                !ValidKey(w.Store) || !ValidKey(w.Warehouse)) ||
            map.Products.Any(p => p is null || p.ProductId == Guid.Empty || !ValidKey(p.Product)) ||
            map.Lots.Any(l => l is null || l.LotId < 1 || !ValidKey(l.Lot)))
            throw new InvalidDataException("Неверная версия, размер или ключ в файле связок.");
        var warehouses = map.Warehouses.Select(w => w.WarehouseId).ToHashSet();
        var products = map.Products.Select(p => p.ProductId).ToHashSet();
        if (warehouses.Count != map.Warehouses.Length || products.Count != map.Products.Length ||
            map.Warehouses.Select(w => (w.Store, w.Warehouse)).Distinct().Count() != warehouses.Count ||
            map.Warehouses.GroupBy(w => w.StoreId).Any(g => g.Select(w => w.Store).Distinct().Count() != 1) ||
            map.Warehouses.GroupBy(w => w.Store).Any(g => g.Select(w => w.StoreId).Distinct().Count() != 1) ||
            map.Products.Select(p => p.Product).Distinct().Count() != products.Count ||
            map.Lots.Select(l => l.LotId).Distinct().Count() != map.Lots.Length ||
            map.Lots.Select(l => (l.WarehouseId, l.ProductId, l.Lot)).Distinct().Count() != map.Lots.Length ||
            map.Lots.Any(l => !warehouses.Contains(l.WarehouseId) || !products.Contains(l.ProductId)))
            throw new InvalidDataException("Связки складов, точек, товаров и партий должны быть однозначными и полными.");
    }

    private static bool ValidKey(string? key) => key is not null && ExternalKey().IsMatch(key);

    internal static void RequireToday(DateOnly day, DateTime capturedUtc, TimeZoneInfo zone)
    {
        if (capturedUtc.Kind != DateTimeKind.Utc ||
            DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(capturedUtc, zone)) != day)
            throw new InvalidDataException("Рабочая дата должна совпадать с местной датой снимка. Исторический снимок не выгружается.");
    }

    private static async Task<(DateTime CapturedUtc, List<ObservedPilotLot> Found)> ReadCurrentAsync(DateOnly day,
        TimeZoneInfo zone, PilotMapping map, CancellationToken token)
    {
        await using var db = new NpgsqlConnection(Program.Setting("RetailReports__Connection"));
        await db.OpenAsync(token);
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", db, tx))
            await readOnly.ExecuteNonQueryAsync(token);
        DateTime captured;
        await using (var clock = new NpgsqlCommand("SELECT statement_timestamp()", db, tx))
            captured = (DateTime)(await clock.ExecuteScalarAsync(token))!;
        RequireToday(day, captured, zone);

        var warehouseMap = map.Warehouses.ToDictionary(w => w.WarehouseId);
        await using (var warehouse = Command("""
            SELECT id, store_id FROM public.inventory_warehouse WHERE id = ANY($1)
            """, warehouseMap.Keys.ToArray()))
        await using (var rows = await warehouse.ExecuteReaderAsync(token))
        {
            var count = 0;
            while (await rows.ReadAsync(token))
            {
                if (rows.IsDBNull(1) || rows.GetGuid(1) != warehouseMap[rows.GetGuid(0)].StoreId)
                    throw new InvalidDataException("Склад не закреплён за указанной точкой в справочнике.");
                count++;
            }
            if (count != warehouseMap.Count)
                throw new InvalidDataException("Один или несколько складов не найдены в справочнике.");
        }
        await using (var products = Command("""
            SELECT count(*) FROM public.inventory_product WHERE id = ANY($1)
            """, map.Products.Select(p => p.ProductId).ToArray()))
            if (!Equals(await products.ExecuteScalarAsync(token), (long)map.Products.Length))
                throw new InvalidDataException("Один или несколько товаров не найдены в справочнике.");

        var found = new List<ObservedPilotLot>();
        await using (var balances = Command("""
            SELECT l.id, l.warehouse_id, l.product_id, count(m.document_id), sum(m.quantity_milli)
            FROM public.inventory_lot l
            LEFT JOIN public.inventory_movement m ON m.lot_id = l.id
            WHERE l.warehouse_id = ANY($1) OR l.id = ANY($2)
            GROUP BY l.id
            LIMIT $3
            """, warehouseMap.Keys.ToArray(), map.Lots.Select(l => l.LotId).ToArray(), MaxLots + 1))
        await using (var rows = await balances.ExecuteReaderAsync(token))
        {
            while (await rows.ReadAsync(token))
            {
                if (found.Count == MaxLots) throw new InvalidDataException("Снимок превышает 100 000 партий; сократите набор складов.");
                var count = rows.GetInt64(3);
                long quantity = 0;
                if (count != 0)
                {
                    var value = rows.GetDecimal(4);
                    if (value is < -MaxMilli or > MaxMilli)
                        throw new InvalidDataException("Остаток партии вне диапазона пилотной сверки.");
                    quantity = decimal.ToInt64(value);
                }
                found.Add(new(rows.GetInt64(0), rows.GetGuid(1), rows.GetGuid(2), count, quantity));
            }
        }
        await tx.RollbackAsync(token);
        return (captured, found);

        NpgsqlCommand Command(string sql, params object[] values)
        {
            var command = new NpgsqlCommand(sql, db, tx);
            foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
            return command;
        }
    }

    internal static (List<(PilotKey Key, long Quantity)> Observed, List<(PilotKey Key, string Reason)> Missing)
        Match(PilotMapping map, IEnumerable<ObservedPilotLot> found)
    {
        var warehouses = map.Warehouses.ToDictionary(w => w.WarehouseId);
        var products = map.Products.ToDictionary(p => p.ProductId);
        var expectedLots = map.Lots.ToDictionary(l => l.LotId);
        var observed = new List<(PilotKey Key, long Quantity)>();
        var missing = new List<(PilotKey Key, string Reason)>();
        foreach (var row in found)
        {
            if (!expectedLots.Remove(row.Id, out var expected))
                throw new InvalidDataException("На выбранном складе есть партия без утверждённой связки; файл не создан.");
            if (row.Warehouse != expected.WarehouseId || row.Product != expected.ProductId)
                throw new InvalidDataException("Учётная партия не принадлежит складу или товару из связки; файл не создан.");
            if (row.MovementCount == 0) missing.Add((Key(expected), "no_movements"));
            else observed.Add((Key(expected), row.QuantityMilli));
        }
        foreach (var expected in expectedLots.Values)
            missing.Add((Key(expected), "not_found"));

        return (Order(observed, x => x.Key).ToList(), Order(missing, x => x.Key).ToList());

        PilotKey Key(PilotLot lot) => new(warehouses[lot.WarehouseId].Store, warehouses[lot.WarehouseId].Warehouse,
            products[lot.ProductId].Product, lot.Lot);
        static IOrderedEnumerable<T> Order<T>(IEnumerable<T> list, Func<T, PilotKey> key) =>
            list.OrderBy(item => key(item).Store, StringComparer.Ordinal).ThenBy(item => key(item).Warehouse, StringComparer.Ordinal)
                .ThenBy(item => key(item).Product, StringComparer.Ordinal).ThenBy(item => key(item).Lot, StringComparer.Ordinal);
    }

    private static void Write(string output, string day, string zone, DateTime captured, PilotMapping map, string mapSha,
        List<(PilotKey Key, long Quantity)> rows, List<(PilotKey Key, string Reason)> missing, CancellationToken token)
    {
        var stage = output + "." + Guid.NewGuid().ToString("N");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(stage);
        else Directory.CreateDirectory(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var csv = Path.Combine(stage, "actual.csv");
            using (var writer = new StreamWriter(csv, false, new UTF8Encoding(false)) { NewLine = "\n" })
            {
                writer.WriteLine(Header);
                foreach (var (key, quantity) in rows)
                {
                    token.ThrowIfCancellationRequested();
                    writer.WriteLine($"{day},{key.Store},{key.Warehouse},{key.Product},{key.Lot},{quantity.ToString(CultureInfo.InvariantCulture)}");
                }
            }

            string csvSha;
            using (var stream = File.OpenRead(csv)) csvSha = Convert.ToHexStringLower(SHA256.HashData(stream));
            using (var file = new FileStream(Path.Combine(stage, "manifest.json"), FileMode.CreateNew))
            {
                JsonSerializer.Serialize(file, new
                {
                    Format = 1, SnapshotMode = "current_book_lot_balances", Day = day, TimeZone = zone,
                    CapturedUtc = captured.ToString("O", CultureInfo.InvariantCulture), MappingSha256 = mapSha,
                    ActualSha256 = csvSha, WarehouseCount = map.Warehouses.Length, ProductCount = map.Products.Length,
                    MappedLotCount = map.Lots.Length, CsvRows = rows.Count, ExplicitZeroRows = rows.Count(x => x.Quantity == 0),
                    NotObserved = missing.Select(m => new { m.Key.Store, m.Key.Warehouse, m.Key.Product, m.Key.Lot, m.Reason })
                }, Receipt);
            }
            token.ThrowIfCancellationRequested();
            Directory.Move(stage, output);
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
    }

    [GeneratedRegex(@"^(?:UTC|[A-Za-z0-9_+-]+(?:/[A-Za-z0-9_+-]+)+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex ZoneId();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ExternalKey();
}

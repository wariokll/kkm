using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Retail.Access.V1;

namespace Retail.Register;

public sealed record HeldBasketSummary(Guid Id, long Revision, string WarehouseId, string PriceTypeId,
    DateTimeOffset UpdatedAt, int LineCount, long TotalKopecks);

internal sealed record HeldBasketContext(string CashierId, string WarehouseId, long Revision);

public sealed partial class StockCache
{
    public void HoldBasket(SaleBasket basket, string warehouseId, User cashier)
    {
        RequireCashier(cashier);
        if (basket.Lines.Count == 0 || !Guid.TryParseExact(warehouseId, "D", out _)
            || basket.WarehouseId is { } bound && bound != warehouseId)
        {
            throw new BasketException(BasketError.InvalidHeldBasket);
        }

        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        var id = basket.ReceiptId.ToString();
        var lines = JsonSerializer.SerializeToUtf8Bytes(basket.Lines);
        var bonus = SerializeHeldBonus(basket.BonusCard);
        if (basket.Held is null)
        {
            using var save = CashSaleCommand(connection, transaction, """
                INSERT INTO held_basket(receipt_id, server, cashier_id, warehouse_id, price_type_id, catalog_epoch,
                    revision, updated_at, status, lines, bonus_card)
                SELECT $id, $origin, $cashier, $warehouse, $price, $epoch, 1, $time, 'held', $lines, $bonus
                WHERE NOT EXISTS (SELECT 1 FROM cash_sale WHERE receipt_id = $id)
                    AND NOT EXISTS (SELECT 1 FROM pending_card_sale WHERE receipt_id = $id)
                ON CONFLICT(receipt_id) DO NOTHING;
                """, ("$id", id), ("$origin", basket.Origin), ("$cashier", cashier.Id), ("$warehouse", warehouseId),
                ("$price", basket.PriceTypeId), ("$epoch", basket.CatalogEpoch), ("$time", HeldTimestamp()), ("$lines", lines), ("$bonus", bonus));
            save.ExecuteNonQuery();
        }

        var revision = basket.Held?.Revision ?? 1;
        using var confirm = CashSaleCommand(connection, transaction, """
            SELECT 1 FROM held_basket WHERE receipt_id = $id AND server = $origin AND cashier_id = $cashier
                AND warehouse_id = $warehouse AND price_type_id = $price AND catalog_epoch = $epoch
                AND status = 'held' AND revision = $revision AND lines = $lines AND bonus_card IS $bonus;
            """, ("$id", id), ("$origin", basket.Origin), ("$cashier", cashier.Id), ("$warehouse", warehouseId),
            ("$price", basket.PriceTypeId), ("$epoch", basket.CatalogEpoch), ("$revision", revision), ("$lines", lines), ("$bonus", bonus));
        if (confirm.ExecuteScalar() is null)
        {
            throw new BasketException(BasketError.HeldBasketChanged);
        }

        transaction.Commit();
        basket.Held = new HeldBasketContext(cashier.Id, warehouseId, revision);
    }

    public IReadOnlyList<HeldBasketSummary> ListHeldBaskets(string origin, User cashier)
    {
        RequireCashier(cashier);
        using var connection = Open();
        using var query = CashSaleCommand(connection, null, """
            SELECT receipt_id, revision, warehouse_id, price_type_id, updated_at, lines
            FROM held_basket WHERE server = $origin AND cashier_id = $cashier AND status = 'held'
            ORDER BY updated_at DESC, receipt_id DESC;
            """, ("$origin", origin), ("$cashier", cashier.Id));
        using var reader = query.ExecuteReader();
        var items = new List<HeldBasketSummary>();
        while (reader.Read())
        {
            items.Add(ReadHeldSummary(reader, ReadHeldLines(reader)));
        }
        return items;
    }

    public SaleBasket OpenHeldBasket(string origin, User cashier, Guid id, long revision, DateOnly date)
    {
        RequireCashier(cashier);
        using var connection = Open();
        using var query = CashSaleCommand(connection, null, """
            SELECT receipt_id, revision, warehouse_id, price_type_id, updated_at, lines, catalog_epoch, bonus_card
            FROM held_basket WHERE receipt_id = $id AND server = $origin AND cashier_id = $cashier
                AND status = 'held' AND revision = $revision;
            """, ("$id", id.ToString()), ("$origin", origin), ("$cashier", cashier.Id), ("$revision", revision));
        using var reader = query.ExecuteReader();
        if (!reader.Read())
        {
            throw new BasketException(BasketError.HeldBasketChanged);
        }

        var lines = ReadHeldLines(reader);
        var bonus = reader.IsDBNull(7) ? null : JsonSerializer.Deserialize<BasketBonusCard>(reader.GetFieldValue<byte[]>(7));
        return SaleBasket.Restore(this, origin, ReadHeldSummary(reader, lines), reader.GetString(6), date, lines, cashier.Id, bonus);
    }

    public void CancelHeldBasket(string origin, User cashier, Guid id, long revision)
    {
        RequireCashier(cashier);
        CancelHeldBasket(origin, cashier.Id, id, revision);
    }

    internal void CancelHeldBasket(string origin, string cashierId, Guid id, long revision)
    {
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var cancel = CashSaleCommand(connection, null, """
            UPDATE held_basket SET status = 'cancelled', lines = NULL, bonus_card = NULL,
                updated_at = CASE WHEN status = 'held' THEN $time ELSE updated_at END
            WHERE receipt_id = $id AND server = $origin AND cashier_id = $cashier AND revision = $revision
                AND status IN ('held', 'cancelled') AND NOT EXISTS (SELECT 1 FROM pending_card_sale WHERE receipt_id = $id)
                AND NOT EXISTS (SELECT 1 FROM pending_marking_cash_sale WHERE receipt_id = $id)
                AND NOT EXISTS (SELECT 1 FROM pending_egais_sale WHERE receipt_id = $id);
            """, ("$id", id.ToString()), ("$origin", origin), ("$cashier", cashierId),
            ("$revision", revision), ("$time", HeldTimestamp()));
        if (cancel.ExecuteNonQuery() != 1)
        {
            throw new BasketException(BasketError.HeldBasketChanged);
        }
    }

    internal void UpdateHeldBasket(SaleBasket basket, HeldBasketContext held, List<BasketLine> lines, BasketBonusCard? bonusCard)
    {
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var update = CashSaleCommand(connection, null, """
            UPDATE held_basket SET lines = $lines, bonus_card = $bonus, revision = revision + 1, updated_at = $time
            WHERE receipt_id = $id AND server = $origin AND cashier_id = $cashier AND revision = $revision AND status = 'held'
                AND NOT EXISTS (SELECT 1 FROM pending_card_sale WHERE receipt_id = $id)
                AND NOT EXISTS (SELECT 1 FROM pending_marking_cash_sale WHERE receipt_id = $id)
                AND NOT EXISTS (SELECT 1 FROM pending_egais_sale WHERE receipt_id = $id);
            """, ("$id", basket.ReceiptId.ToString()), ("$origin", basket.Origin), ("$cashier", held.CashierId),
            ("$revision", held.Revision), ("$lines", JsonSerializer.SerializeToUtf8Bytes(lines)),
            ("$bonus", SerializeHeldBonus(bonusCard)), ("$time", HeldTimestamp()));
        if (update.ExecuteNonQuery() != 1)
        {
            throw new BasketException(BasketError.HeldBasketChanged);
        }
    }

    private static void MarkHeldBasketPaid(SqliteConnection connection, SqliteTransaction transaction, SaleBasket basket)
    {
        if (basket.Held is { } held)
        {
            MarkHeldBasketPaid(connection, transaction, basket.ReceiptId, basket.Origin, held.CashierId, held.Revision);
        }
    }

    private static void MarkHeldBasketPaid(SqliteConnection connection, SqliteTransaction transaction, Guid id, string origin,
        string cashier, long revision)
    {
        using var update = CashSaleCommand(connection, transaction, """
            UPDATE held_basket SET status = 'paid', lines = NULL, bonus_card = NULL, updated_at = $time
            WHERE receipt_id = $id AND server = $origin AND cashier_id = $cashier AND revision = $revision AND status = 'held';
            """, ("$id", id.ToString()), ("$origin", origin), ("$cashier", cashier),
            ("$revision", revision), ("$time", HeldTimestamp()));
        if (update.ExecuteNonQuery() != 1)
        {
            throw new CashPaymentException(CashPaymentError.HeldBasketChanged);
        }
    }

    private static void RequireCashier(User cashier)
    {
        if (!Guid.TryParseExact(cashier.Id, "D", out _) || !RegisterSession.CanUseRegister(cashier))
        {
            throw new BasketException(BasketError.InvalidHeldBasket);
        }
    }

    private static string HeldTimestamp() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    private static object SerializeHeldBonus(BasketBonusCard? card) =>
        card is null ? DBNull.Value : JsonSerializer.SerializeToUtf8Bytes(card);

    private static BasketLine[] ReadHeldLines(SqliteDataReader row) =>
        JsonSerializer.Deserialize<BasketLine[]>(row.GetFieldValue<byte[]>(5)) is { Length: > 0 } lines ? lines
            : throw new InvalidDataException("The saved basket has no lines.");

    private static HeldBasketSummary ReadHeldSummary(SqliteDataReader row, BasketLine[] lines) =>
        new(Guid.Parse(row.GetString(0)), row.GetInt64(1), row.GetString(2), row.GetString(3),
            DateTimeOffset.Parse(row.GetString(4), CultureInfo.InvariantCulture), lines.Length, lines.Sum(line => line.TotalKopecks));
}

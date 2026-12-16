using Google.Protobuf;
using Retail.Inventory.V1;

namespace Retail.Register;

public sealed record BasketBonusCard(string CardId, string CustomerId, string CustomerName, string ProgramId,
    int AccrualBasisPoints);

public sealed record BonusCardLookup(BonusCard Card, bool FromCache);

public sealed partial class StockCache
{
    internal BonusCard? FindCachedBonusCard(string origin, string code)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var catalog = ReadCatalogCursor(connection, transaction, origin);
        using var lookup = CashSaleCommand(connection, transaction, """
            SELECT card FROM cached_bonus_card WHERE server = $server AND epoch = $epoch AND code = $code;
            """, ("$server", origin), ("$epoch", catalog.Epoch), ("$code", code));
        return catalog.Ready && lookup.ExecuteScalar() is byte[] data ? BonusCard.Parser.ParseFrom(data) : null;
    }

    internal void RememberBonusCard(string origin, BonusCard card)
    {
        var snapshot = card.Clone();
        snapshot.BalanceKopecks = 0;
        snapshot.AvailableKopecks = 0;
        using var connection = Open();
        using var save = CashSaleCommand(connection, null, """
            INSERT INTO cached_bonus_card(server, epoch, code, card)
            VALUES ($server, $epoch, $code, $card)
            ON CONFLICT(server, epoch, code) DO UPDATE SET card = excluded.card;
            """, ("$server", origin), ("$epoch", snapshot.CacheEpoch), ("$code", snapshot.Code), ("$card", snapshot.ToByteArray()));
        save.ExecuteNonQuery();
    }

    public long? FindCashBonusDelta(Guid receiptId)
    {
        using var connection = Open();
        using var lookup = CashSaleCommand(connection, null, "SELECT bonus_delta_kopecks FROM cash_sale WHERE receipt_id = $id;",
            ("$id", receiptId.ToString()));
        return lookup.ExecuteScalar() is long delta ? delta : null;
    }
}

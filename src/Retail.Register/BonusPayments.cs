using Microsoft.Data.Sqlite;
using Retail.Inventory.V1;

namespace Retail.Register;

public sealed partial class StockCache
{
    private Guid PrepareBonusPayment(SaleBasket basket, string cashier, long amount)
    {
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var card = CashSaleCommand(connection, transaction, "SELECT 1 FROM pending_card_sale WHERE receipt_id = $id;",
            ("$id", basket.ReceiptId.ToString()));
        if (card.ExecuteScalar() is not null)
        {
            throw new CashPaymentException(CashPaymentError.CardPaymentPending);
        }
        if (ReadCashReceipt(connection, transaction, basket.ReceiptId) is { } posted)
        {
            return posted.BonusReservationId ?? throw new CashPaymentException(CashPaymentError.ReceiptConflict);
        }

        RequireNoPendingEgaisPayment(connection, transaction);
        RequireCurrentSaleCatalog(connection, transaction, basket, cashier);

        var id = Guid.CreateVersion7();
        using var insert = CashSaleCommand(connection, transaction, """
            INSERT INTO pending_bonus_payment(receipt_id, reservation_id, server, cashier_id, register_id, epoch, amount_kopecks)
            VALUES ($receipt, $id, $origin, $cashier, $register, $epoch, $amount)
            ON CONFLICT(receipt_id) DO NOTHING;
            """, ("$receipt", basket.ReceiptId.ToString()), ("$id", id.ToString()), ("$origin", basket.Origin),
            ("$cashier", cashier), ("$register", ReadRegisterId(connection, transaction).ToString()), ("$epoch", basket.CatalogEpoch), ("$amount", amount));
        insert.ExecuteNonQuery();
        using var request = CashSaleCommand(connection, transaction, """
            SELECT reservation_id FROM pending_bonus_payment
            WHERE receipt_id = $receipt AND server = $origin AND cashier_id = $cashier AND epoch = $epoch AND amount_kopecks = $amount;
            """, ("$receipt", basket.ReceiptId.ToString()), ("$origin", basket.Origin), ("$cashier", cashier),
            ("$epoch", basket.CatalogEpoch), ("$amount", amount));
        if (request.ExecuteScalar() is not string saved)
        {
            throw new CashPaymentException(CashPaymentError.BonusPaymentPending);
        }
        transaction.Commit();
        return Guid.Parse(saved);
    }

    private static async Task ConfirmBonusPaymentAsync(SqliteConnection connection, SqliteTransaction transaction,
        CashReceipt receipt, RegisterSession? session, CancellationToken token)
    {
        using var pending = CashSaleCommand(connection, transaction, """
            SELECT reservation_id FROM pending_bonus_payment WHERE receipt_id = $receipt;
            """, ("$receipt", receipt.Id.ToString()));
        var id = pending.ExecuteScalar() as string;
        if (id != receipt.BonusReservationId?.ToString())
        {
            throw new CashPaymentException(CashPaymentError.BonusPaymentPending);
        }

        if (id is not null)
        {
            await session!.ReserveBonusPaymentAsync(receipt.ToSaleRequest(), token).ConfigureAwait(false);
            RemoveBonusIntent(connection, transaction, id);
        }
    }

    internal async Task ReleaseAbandonedBonusPaymentsAsync(RegisterSession session, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            using var connection = Open();
            using var transaction = connection.BeginTransaction(deferred: false);
            var catalog = ReadCatalogCursor(connection, transaction, session.Origin);
            using var lookup = CashSaleCommand(connection, transaction, """
                SELECT reservation_id, receipt_id, register_id FROM pending_bonus_payment
                WHERE server = $origin AND cashier_id = $cashier AND epoch = $epoch ORDER BY receipt_id LIMIT 1;
                """, ("$origin", session.Origin), ("$cashier", session.User.Id), ("$epoch", catalog.Epoch));
            ReleaseBonusPaymentRequest request;
            using (var row = lookup.ExecuteReader())
            {
                if (!row.Read())
                {
                    return;
                }

                request = new ReleaseBonusPaymentRequest
                {
                    ReservationId = row.GetString(0), ReceiptId = row.GetString(1), RegisterId = row.GetString(2),
                    CacheEpoch = catalog.Epoch
                };
            }

            await session.ReleaseBonusPaymentAsync(request, token).ConfigureAwait(false);
            RemoveBonusIntent(connection, transaction, request.ReservationId);
            transaction.Commit();
        }
    }

    private static void RemoveBonusIntent(SqliteConnection connection, SqliteTransaction transaction, string id)
    {
        using var remove = CashSaleCommand(connection, transaction, "DELETE FROM pending_bonus_payment WHERE reservation_id = $id;",
            ("$id", id));
        remove.ExecuteNonQuery();
    }
}

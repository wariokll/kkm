using System.Text.Json;
using Grpc.Core;
using Microsoft.Data.Sqlite;
using Retail.Inventory.V1;

namespace Retail.Register;

public sealed partial class StockCache
{
    private static void InitializeEgaisCashSales(SqliteCommand schema)
    {
        schema.CommandText = """
            CREATE TABLE IF NOT EXISTS pending_egais_sale (
                singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
                receipt_id TEXT NOT NULL UNIQUE,
                shift_id TEXT NOT NULL,
                connection TEXT NOT NULL,
                held_revision INTEGER,
                receipt BLOB NOT NULL
            );
            CREATE TABLE IF NOT EXISTS cash_egais_cancellation (
                receipt_id TEXT PRIMARY KEY NOT NULL,
                receipt BLOB NOT NULL,
                completed INTEGER NOT NULL DEFAULT 0,
                virtual_number INTEGER
            );
            CREATE TABLE IF NOT EXISTS cash_egais_card_refund (
                receipt_id TEXT PRIMARY KEY NOT NULL REFERENCES cash_egais_cancellation(receipt_id),
                operation_id TEXT NOT NULL UNIQUE,
                status INTEGER
            );
            CREATE TABLE IF NOT EXISTS pending_egais_return (
                singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
                receipt_id TEXT NOT NULL UNIQUE,
                shift_id TEXT NOT NULL,
                receipt BLOB NOT NULL,
                approval BLOB NOT NULL,
                terminal_operation_id TEXT,
                terminal_status INTEGER
            );
            """;
        schema.ExecuteNonQuery();
    }

    public bool HasPendingEgaisSale()
    {
        using var connection = Open();
        using var check = CashSaleCommand(connection, null, "SELECT 1 FROM pending_egais_sale;");
        return check.ExecuteScalar() is not null;
    }

    public bool HasPendingEgaisCashSale(string origin, string cashierId)
    {
        using var connection = Open();
        return ReadPendingEgaisPayment(connection, null)?.Receipt is { TerminalOperationId: null } receipt
            && receipt.Origin == origin && receipt.CashierId == cashierId;
    }

    internal async Task<CashReceipt> SaveEgaisCashSaleAsync(RegisterSession session, SaleBasket basket, string warehouse,
        long received, IEgaisFiscalDevice device, string utm, CancellationToken token, long bonus)
    {
        RequireSaleContext(basket, warehouse, session.User);
        if (bonus < 0 || bonus > basket.TotalKopecks || bonus != 0 && basket.BonusCard is null)
        {
            throw new CashPaymentException(CashPaymentError.InvalidBonusPayment);
        }
        if (received < basket.TotalKopecks - bonus)
        {
            throw new CashPaymentException(CashPaymentError.InsufficientCash);
        }
        return await PrepareEgaisPaymentAsync(session, basket, warehouse, received, card: false, device, utm, token, bonus).ConfigureAwait(false)
            ?? await RecoverEgaisCashSaleAsync(session, basket.ReceiptId, token).ConfigureAwait(false)
            ?? throw new CashPaymentException(CashPaymentError.EgaisPaymentPending);
    }

    private async Task<CashReceipt?> PrepareEgaisPaymentAsync(RegisterSession session, SaleBasket basket, string warehouse,
        long received, bool card, IEgaisFiscalDevice device, string utm, CancellationToken token, long bonus = 0)
    {
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (HasEgaisCancellation(connection, transaction, basket.ReceiptId))
        {
            throw new CashPaymentException(CashPaymentError.EgaisCancellationUnavailable);
        }
        var existing = ReadCashReceipt(connection, transaction, basket.ReceiptId);
        if (existing is not null)
        {
            if (existing.EgaisSale is null)
            {
                throw new CashPaymentException(CashPaymentError.ReceiptConflict);
            }
            RequireSameEgaisBasket(existing, session, basket, warehouse, received, card, bonus);
            return existing;
        }

        var pending = ReadPendingEgaisPayment(connection, transaction);
        if (pending is null)
        {
            RequireNoPendingEgaisPayment(connection, transaction);
            var ageCheck = RequireCurrentSaleCatalog(connection, transaction, basket, session.User.Id, permitEgais: true);
            var eligible = CheckCashEgaisBasket(connection, transaction, basket);
            var bonusLimit = basket.Lines.Where(line => eligible.Contains(line.Product.Id)).Sum(line => line.TotalKopecks);
            if (bonus > bonusLimit)
            {
                throw new CashPaymentException(CashPaymentError.InvalidBonusPayment);
            }
            var lines = AllocateBonusPayment(basket.Lines, bonusLimit, bonus, eligible);
            await SaveEgaisPaymentIntentAsync(connection, transaction, session, basket, warehouse, lines, received, bonus, card, device, utm, ageCheck, token)
                .ConfigureAwait(false);
        }
        else
        {
            if (pending.Receipt.Id != basket.ReceiptId)
            {
                throw new CashPaymentException(CashPaymentError.EgaisPaymentPending);
            }
            RequireSameEgaisBasket(pending.Receipt, session, basket, warehouse, received, card, bonus);
        }
        transaction.Commit();
        return null;
    }

    internal async Task<CashReceipt?> RecoverEgaisCashSaleAsync(RegisterSession session, Guid? receiptId, CancellationToken token)
    {
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        var pending = ReadPendingEgaisPayment(connection, transaction);
        if (pending is null)
        {
            return receiptId is { } id ? ReadCashReceipt(connection, transaction, id) : null;
        }
        var receipt = pending.Receipt;
        if (receiptId is { } expected && receipt.Id != expected)
        {
            throw new CashPaymentException(CashPaymentError.EgaisPaymentPending);
        }
        if (receipt.CashierId != session.User.Id || receipt.Origin != session.Origin || receipt.TerminalOperationId.HasValue)
        {
            return null;
        }
        if (HasEgaisCancellation(connection, transaction, receipt.Id))
        {
            return null;
        }
        if (ReadCashReceipt(connection, transaction, receipt.Id) is { } paid)
        {
            return paid;
        }

        var authorized = await RequireSignedEgaisSaleAsync(connection, transaction, session, pending, token).ConfigureAwait(false);
        SaveAuthorizedEgaisPayment(connection, transaction, session, pending, authorized);
        transaction.Commit();
        return authorized;
    }

    private static async Task<CashReceipt> RequireSignedEgaisSaleAsync(SqliteConnection connection, SqliteTransaction transaction,
        RegisterSession session, PendingEgaisPayment pending, CancellationToken token)
    {
        var receipt = pending.Receipt;
        if (receipt.EgaisSale is { Signature.Length: > 0, VerificationUrl.Length: > 0 })
        {
            return receipt;
        }
        EgaisSaleCheque? cheque;
        try
        {
            cheque = await session.AuthorizeEgaisCashSaleAsync(receipt, pending.Connection, token).ConfigureAwait(false);
        }
        catch (CashPaymentException error) when (error.Error is CashPaymentError.EgaisRejected or CashPaymentError.InsufficientBonusBalance)
        {
            DeletePendingEgaisSale(connection, transaction, receipt.Id);
            transaction.Commit();
            throw;
        }
        if (cheque is { Status: EgaisSaleChequeStatus.Rejected or EgaisSaleChequeStatus.Cancelled })
        {
            DeletePendingEgaisSale(connection, transaction, receipt.Id);
            transaction.Commit();
            throw new CashPaymentException(CashPaymentError.EgaisRejected);
        }
        if (cheque is { Status: EgaisSaleChequeStatus.Unknown })
        {
            throw new CashPaymentException(CashPaymentError.EgaisOutcomeUnknown);
        }
        if (cheque is not { Status: EgaisSaleChequeStatus.Signed, CancellationStatus: EgaisSaleChequeStatus.Unspecified,
                VerificationUrl.Length: > 0, Signature.Length: > 0 })
        {
            throw new CashPaymentException(CashPaymentError.EgaisPaymentPending);
        }

        return receipt with
        {
            EgaisSale = receipt.EgaisSale! with { VerificationUrl = cheque.VerificationUrl, Signature = cheque.Signature }
        };
    }

    private static void SaveAuthorizedEgaisPayment(SqliteConnection connection, SqliteTransaction transaction, RegisterSession session,
        PendingEgaisPayment pending, CashReceipt receipt)
    {
        if (pending.HeldRevision is { } revision)
        {
            MarkHeldBasketPaid(connection, transaction, receipt.Id, receipt.Origin, receipt.CashierId, revision);
        }
        WriteCashReceipt(connection, transaction, receipt, JsonSerializer.SerializeToUtf8Bytes(receipt), session: session);
    }

    private static HashSet<string> CheckCashEgaisBasket(SqliteConnection connection, SqliteTransaction transaction, SaleBasket basket)
    {
        var marked = 0;
        var eligible = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in basket.Lines)
        {
            var product = ReadCatalogProduct(connection, transaction, basket.Origin, line.Product.Id, byBarcode: false);
            var count = line.EgaisMarks?.Count ?? 0;
            if (product is { RequiresEgaisMark: true })
            {
                if (count == 0 || count * 1000L != line.QuantityMilli)
                {
                    throw new CashPaymentException(CashPaymentError.EgaisMissingMarks);
                }
                marked += count;
            }
            else if (count != 0)
            {
                throw new CashPaymentException(CashPaymentError.CatalogChanged);
            }
            else if (product is not null && !SaleBasket.IsAlcohol(product))
            {
                eligible.Add(line.Product.Id);
            }
        }
        if (marked is 0 or > 100)
        {
            throw new CashPaymentException(CashPaymentError.EgaisMissingMarks);
        }
        return eligible;
    }

    private static async Task SaveEgaisPaymentIntentAsync(SqliteConnection connection, SqliteTransaction transaction, RegisterSession session,
        SaleBasket basket, string warehouse, BasketLine[] lines, long received, long bonus, bool card, IEgaisFiscalDevice device,
        string utm, AgeCheck? ageCheck, CancellationToken token)
    {
        RequireFreeEgaisFiscalSlot(connection, transaction);
        var fiscal = await device.GetNextEgaisDocumentAsync(token).ConfigureAwait(false);
        var receipt = new CashReceipt(basket.ReceiptId, ReadRegisterId(connection, transaction), basket.Origin, basket.CatalogEpoch,
            warehouse, basket.PriceTypeId, session.User.Id, session.User.Login, DateTimeOffset.UtcNow, lines,
            basket.TotalKopecks, basket.VatKopecks, received, card ? 0 : received - (basket.TotalKopecks - bonus), fiscal.ShiftId,
            BonusCard: basket.BonusCard, BonusReservationId: bonus > 0 ? Guid.CreateVersion7() : null,
            TerminalOperationId: card ? Guid.CreateVersion7() : null,
            EgaisSale: new CashEgaisSale(Guid.CreateVersion7(), fiscal), AgeVerification: ageCheck, IncludeAgeEvidenceInSync: ageCheck is not null);
        using var start = CashSaleCommand(connection, transaction, """
            INSERT INTO pending_egais_sale(singleton, receipt_id, shift_id, connection, held_revision, receipt)
            SELECT 1, $id, $shift, $utm, $revision, $receipt
            WHERE $revision IS NULL OR EXISTS (SELECT 1 FROM held_basket
                WHERE receipt_id = $id AND cashier_id = $cashier AND server = $origin AND status = 'held' AND revision = $revision);
            """, ("$id", receipt.Id.ToString()), ("$shift", fiscal.ShiftId.ToString()), ("$utm", utm),
            ("$revision", (object?)basket.Held?.Revision ?? DBNull.Value), ("$receipt", JsonSerializer.SerializeToUtf8Bytes(receipt)),
            ("$cashier", receipt.CashierId), ("$origin", receipt.Origin));
        if (start.ExecuteNonQuery() != 1)
        {
            throw new CashPaymentException(CashPaymentError.HeldBasketChanged);
        }
    }

    private static void RequireSameEgaisBasket(CashReceipt receipt, RegisterSession session, SaleBasket basket, string warehouse,
        long received, bool card, long bonus)
    {
        if (receipt.CashierId != session.User.Id || receipt.Origin != session.Origin || receipt.WarehouseId != warehouse
            || receipt.CatalogEpoch != basket.CatalogEpoch || receipt.PriceTypeId != basket.PriceTypeId
            || receipt.CashReceivedKopecks != received || receipt.BonusCard != basket.BonusCard || receipt.TerminalOperationId.HasValue != card
            || receipt.BonusPaymentKopecks != bonus
            || !JsonSerializer.SerializeToUtf8Bytes(receipt.Lines.Select(line => line with { BonusPaymentKopecks = 0 })).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(basket.Lines)))
        {
            throw new CashPaymentException(CashPaymentError.ReceiptConflict);
        }
    }

    private static void RequireNoPendingEgaisPayment(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var check = CashSaleCommand(connection, transaction, "SELECT 1 FROM pending_egais_sale UNION ALL SELECT 1 FROM pending_egais_return;");
        if (check.ExecuteScalar() is not null)
        {
            throw new CashPaymentException(CashPaymentError.EgaisPaymentPending);
        }
    }

    private static void RequireFreeEgaisFiscalSlot(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var waiting = CashSaleCommand(connection, transaction, """
            SELECT EXISTS (SELECT 1 FROM cash_sale_fiscal fiscal WHERE confirmation IS NULL
                    AND NOT EXISTS (SELECT 1 FROM cash_egais_cancellation cancelled WHERE cancelled.receipt_id = fiscal.receipt_id)
                    AND NOT EXISTS (SELECT 1 FROM cash_marked_cancellation cancelled WHERE cancelled.receipt_id = fiscal.receipt_id))
                OR EXISTS (SELECT 1 FROM pending_card_sale);
            """);
        if ((long)waiting.ExecuteScalar()! != 0)
        {
            throw new CashPaymentException(CashPaymentError.EgaisDeviceBusy);
        }
    }

    private static PendingEgaisPayment? ReadPendingEgaisPayment(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var query = CashSaleCommand(connection, transaction, "SELECT connection, held_revision, receipt FROM pending_egais_sale;");
        using var row = query.ExecuteReader();
        return row.Read() ? new PendingEgaisPayment(row.GetString(0), row.IsDBNull(1) ? null : row.GetInt64(1),
            JsonSerializer.Deserialize<CashReceipt>(row.GetFieldValue<byte[]>(2))!) : null;
    }

    private static void DeletePendingEgaisSale(SqliteConnection connection, SqliteTransaction transaction, Guid receipt)
    {
        using var delete = CashSaleCommand(connection, transaction, "DELETE FROM pending_egais_sale WHERE receipt_id = $id;",
            ("$id", receipt.ToString()));
        delete.ExecuteNonQuery();
    }

    private sealed record PendingEgaisPayment(string Connection, long? HeldRevision, CashReceipt Receipt);
}

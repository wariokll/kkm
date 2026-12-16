using System.Text.Json;
using Google.Protobuf;
using Microsoft.Data.Sqlite;
using Retail.Access.V1;
using Retail.Inventory.V1;

namespace Retail.Register;

public sealed record CardSaleOutcome(CardPaymentStatus Status, CashReceipt? Receipt);

public sealed partial class StockCache
{
    public CashReceipt? FindPendingCardSale(string origin, string cashierId)
    {
        using var connection = Open();
        return ReadPendingCardSale(connection, null, origin, cashierId)?.Receipt;
    }

    public async Task<CardSaleOutcome> PayByCardAsync(SaleBasket basket, string warehouseId, User cashier,
        IFiscalShiftDevice fiscal, ICardTerminal terminal, CancellationToken token, RegisterSession? session = null)
    {
        RequireSaleContext(basket, warehouseId, cashier);
        if (basket.TotalKopecks <= 0)
        {
            throw new CashPaymentException(CashPaymentError.InvalidCardPayment);
        }

        CashReceipt receipt;
        using (var connection = Open())
        {
            using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
            durability.ExecuteNonQuery();
            using var transaction = connection.BeginTransaction(deferred: false);
            var pending = ReadPendingCardSale(connection, transaction, basket.Origin, cashier.Id);
            var existing = ReadCashReceipt(connection, transaction, basket.ReceiptId);
            if (pending is not null && pending.Receipt.Id != basket.ReceiptId)
            {
                throw new CashPaymentException(CashPaymentError.CardPaymentPending);
            }

            var known = existing ?? pending?.Receipt;
            var ageCheck = known?.AgeVerification;
            if (known is null)
            {
                RequireNoPendingEgaisPayment(connection, transaction);
                ageCheck = RequireCurrentSaleCatalog(connection, transaction, basket, cashier.Id);
            }
            var shift = known?.ShiftId ?? (await fiscal.GetOpenShiftForPaymentAsync(token).ConfigureAwait(false)
                ?? throw new FiscalShiftException(FiscalShiftError.NoOpenShift)).Id;
            var operation = known?.TerminalOperationId ?? Guid.CreateVersion7();
            receipt = new CashReceipt(basket.ReceiptId, ReadRegisterId(connection, transaction), basket.Origin, basket.CatalogEpoch,
                warehouseId, basket.PriceTypeId, cashier.Id, cashier.Login, known?.CreatedAt ?? DateTimeOffset.UtcNow,
                basket.Lines.ToArray(), basket.TotalKopecks, basket.VatKopecks, 0, 0, shift, BonusCard: basket.BonusCard,
                TerminalOperationId: operation, AgeVerification: ageCheck,
                IncludeAgeEvidenceInSync: known?.IncludeAgeEvidenceInSync ?? (ageCheck is not null));
            var body = JsonSerializer.SerializeToUtf8Bytes(receipt);
            if (known is not null && !body.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(known)))
            {
                throw new CashPaymentException(CashPaymentError.ReceiptConflict);
            }
            if (existing is not null)
            {
                return new CardSaleOutcome(CardPaymentStatus.Approved, existing);
            }

            if (pending is null)
            {
                var proof = session?.SignReceipt(receipt, receipt.ToSaleRequest().ToByteArray());
                using var start = CashSaleCommand(connection, transaction, """
                    INSERT INTO pending_card_sale(receipt_id, operation_id, server, cashier_id, shift_id, held_revision, receipt,
                        receipt_key_id, receipt_signature)
                    SELECT $id, $operation, $origin, $cashier, $shift, $held_revision, $receipt, $key, $signature
                    WHERE NOT EXISTS (SELECT 1 FROM pending_bonus_payment WHERE receipt_id = $id)
                        AND ($held_revision IS NULL OR EXISTS (SELECT 1 FROM held_basket
                            WHERE receipt_id = $id AND cashier_id = $cashier AND server = $origin
                                AND status = 'held' AND revision = $held_revision))
                    ON CONFLICT DO NOTHING;
                    """, ("$id", receipt.Id.ToString()), ("$operation", operation.ToString()),
                    ("$origin", receipt.Origin), ("$cashier", receipt.CashierId), ("$shift", shift.ToString()),
                    ("$held_revision", (object?)basket.Held?.Revision ?? DBNull.Value), ("$receipt", body),
                    ("$key", (object?)proof?.KeyId ?? DBNull.Value), ("$signature", (object?)proof?.Signature ?? DBNull.Value));
                if (start.ExecuteNonQuery() != 1)
                {
                    throw new CashPaymentException(CashPaymentError.CardPaymentPending);
                }
            }

            token.ThrowIfCancellationRequested();
            transaction.Commit();
        }

        var result = await terminal.PayAsync(ToCardRequest(receipt), token).ConfigureAwait(false);
        return FinishCardSale(receipt, result, token);
    }

    public async Task<CardSaleOutcome?> RecoverCardSaleAsync(string origin, string cashierId, ICardTerminal terminal,
        bool cancel, CancellationToken token)
    {
        var receipt = FindPendingCardSale(origin, cashierId);
        if (receipt is null)
        {
            return null;
        }

        return await RecoverCardSaleAsync(receipt, terminal, cancel, token).ConfigureAwait(false);
    }

    internal async Task ReconcilePreviousCardPaymentsAsync(string origin, string activeCashier, ICardTerminal terminal,
        CancellationToken token)
    {
        var receipts = new List<CashReceipt>();
        using (var connection = Open())
        using (var query = CashSaleCommand(connection, null, """
            SELECT receipt FROM pending_card_sale WHERE server = $origin AND cashier_id <> $active
                AND receipt_key_id IS NOT NULL AND receipt_signature IS NOT NULL ORDER BY receipt_id;
            """, ("$origin", origin), ("$active", activeCashier)))
        using (var row = query.ExecuteReader())
        {
            while (row.Read())
            {
                receipts.Add(JsonSerializer.Deserialize<CashReceipt>(row.GetFieldValue<byte[]>(0))
                    ?? throw new InvalidDataException("A pending card receipt is missing."));
            }
        }

        foreach (var receipt in receipts)
        {
            token.ThrowIfCancellationRequested();
            await RecoverCardSaleAsync(receipt, terminal, cancel: false, token).ConfigureAwait(false);
        }
    }

    private async Task<CardSaleOutcome?> RecoverCardSaleAsync(CashReceipt receipt, ICardTerminal terminal, bool cancel,
        CancellationToken token)
    {
        var request = ToCardRequest(receipt);
        var result = cancel ? await terminal.CancelAsync(request, token).ConfigureAwait(false)
            : await terminal.FindAsync(request, token).ConfigureAwait(false);
        return result is null ? null : FinishCardSale(receipt, result, token);
    }

    private CardSaleOutcome FinishCardSale(CashReceipt receipt, CardPaymentResult result, CancellationToken token)
    {
        if (result.Request != ToCardRequest(receipt) || !Enum.IsDefined(result.Status))
        {
            throw new InvalidDataException("The terminal response does not match the stored sale.");
        }

        token.ThrowIfCancellationRequested();
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        var pending = ReadPendingCardSale(connection, transaction, receipt.Origin, receipt.CashierId);
        if (pending is null || pending.Receipt.TerminalOperationId != receipt.TerminalOperationId)
        {
            var existing = ReadCashReceipt(connection, transaction, receipt.Id);
            if (result.Status == CardPaymentStatus.Approved && existing?.TerminalOperationId != receipt.TerminalOperationId)
            {
                throw new InvalidDataException("An approved terminal payment has no matching local operation.");
            }
            return new CardSaleOutcome(result.Status, result.Status == CardPaymentStatus.Approved ? existing : null);
        }

        CashReceipt? paid = null;
        if (result.Status == CardPaymentStatus.Approved)
        {
            if (pending.ReturnApproval is { } approval)
            {
                WriteApprovedReturn(connection, transaction, receipt, approval, pendingProof: pending.Proof);
            }
            else
            {
                if (pending.HeldRevision is { } revision)
                {
                    MarkHeldBasketPaid(connection, transaction, receipt.Id, receipt.Origin, receipt.CashierId, revision);
                }
                WriteCashReceipt(connection, transaction, receipt, JsonSerializer.SerializeToUtf8Bytes(receipt), pendingProof: pending.Proof);
            }
            paid = receipt;
        }

        using var remove = CashSaleCommand(connection, transaction, "DELETE FROM pending_card_sale WHERE operation_id = $id;",
            ("$id", result.Request.OperationId.ToString()));
        remove.ExecuteNonQuery();
        transaction.Commit();
        return new CardSaleOutcome(result.Status, paid);
    }

    private static CardPaymentRequest ToCardRequest(CashReceipt receipt) =>
        new(receipt.TerminalOperationId!.Value, receipt.Id, receipt.RegisterId, receipt.TotalKopecks, receipt.OriginalTerminalOperationId);

    private static void StorePendingCardRefund(SqliteConnection connection, SqliteTransaction transaction, CashReceipt receipt,
        RegisterReturnApproval approval, RegisterReceiptProof? proof)
    {
        using var store = CashSaleCommand(connection, transaction, """
            INSERT INTO pending_card_sale(receipt_id, operation_id, server, cashier_id, shift_id, receipt, return_approval,
                receipt_key_id, receipt_signature)
            VALUES ($id, $id, $origin, $cashier, $shift, $receipt, $approval, $key, $signature) ON CONFLICT DO NOTHING;
            """, ("$id", receipt.Id.ToString()), ("$origin", receipt.Origin), ("$cashier", receipt.CashierId),
            ("$shift", receipt.ShiftId!.Value.ToString()), ("$receipt", JsonSerializer.SerializeToUtf8Bytes(receipt)),
            ("$approval", approval.ToByteArray()), ("$key", (object?)proof?.KeyId ?? DBNull.Value),
            ("$signature", (object?)proof?.Signature ?? DBNull.Value));
        if (store.ExecuteNonQuery() != 1)
        {
            throw new CashReturnException(CashReturnError.CardRefundPending);
        }
    }

    private static PendingCardSale? ReadPendingCardSale(SqliteConnection connection, SqliteTransaction? transaction,
        string origin, string cashier)
    {
        using var read = CashSaleCommand(connection, transaction, """
            SELECT receipt, held_revision, return_approval, receipt_key_id, receipt_signature
            FROM pending_card_sale WHERE server = $origin AND cashier_id = $cashier;
            """, ("$origin", origin), ("$cashier", cashier));
        using var row = read.ExecuteReader();
        return row.Read() ? new PendingCardSale(JsonSerializer.Deserialize<CashReceipt>(row.GetFieldValue<byte[]>(0))!,
            row.IsDBNull(1) ? null : row.GetInt64(1), row.IsDBNull(2) ? null : RegisterReturnApproval.Parser.ParseFrom(row.GetFieldValue<byte[]>(2)),
            row.IsDBNull(3) ? null : new RegisterReceiptProof(row.GetString(3), row.GetFieldValue<byte[]>(4))) : null;
    }

    private sealed record PendingCardSale(CashReceipt Receipt, long? HeldRevision, RegisterReturnApproval? ReturnApproval,
        RegisterReceiptProof? Proof);
}

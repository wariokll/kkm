using Microsoft.Data.Sqlite;
using Retail.Inventory.V1;

namespace Retail.Register;

public sealed record EgaisCardRefundOutcome(CashReceipt Receipt, CardPaymentStatus? TerminalStatus, EgaisSaleCheque? Cheque);

public sealed partial class StockCache
{
    public CashReceipt? FindUnfiscalizedEgaisCardSale(string origin, string cashierId)
    {
        using var connection = Open();
        return ReadUnfiscalizedEgaisCardSale(connection, null, origin, cashierId);
    }

    private static CashReceipt? ReadUnfiscalizedEgaisCardSale(SqliteConnection connection, SqliteTransaction? transaction,
        string origin, string cashierId)
    {
        if (ReadPendingEgaisPayment(connection, transaction)?.Receipt is not { TerminalOperationId: not null } pending
            || pending.Origin != origin || pending.CashierId != cashierId || ReadFiscalConfirmation(connection, transaction, pending.Id) is not null)
        {
            return null;
        }
        return ReadCashReceipt(connection, transaction, pending.Id);
    }

    internal async Task<EgaisCardRefundOutcome?> RefundEgaisCardSaleAsync(RegisterSession session, Guid? receiptId, IEgaisFiscalDevice device,
        ICardTerminal terminal, CancellationToken token)
    {
        var receipt = await PrepareEgaisCardRefundAsync(session, receiptId, device, token).ConfigureAwait(false);
        if (receipt is null)
        {
            return null;
        }
        var status = await ProcessEgaisCardRefundAsync(receipt, terminal, submit: receiptId.HasValue, token).ConfigureAwait(false);
        var cheque = status == CardPaymentStatus.Approved
            ? await RecoverEgaisCashCancellationAsync(session, token, receipt.Id).ConfigureAwait(false)
                ?? await session.ReadEgaisCashChequeAsync(receipt, token).ConfigureAwait(false)
            : null;
        return new EgaisCardRefundOutcome(receipt, status, cheque);
    }

    private async Task<CashReceipt?> PrepareEgaisCardRefundAsync(RegisterSession session, Guid? receiptId,
        IEgaisFiscalDevice device, CancellationToken token)
    {
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        var active = ReadUnfiscalizedEgaisCardSale(connection, transaction, session.Origin, session.User.Id);
        if (receiptId is null)
        {
            return active is not null && ReadEgaisCardRefund(connection, transaction, active.Id) is not null ? active : null;
        }
        if (ReadCashReceipt(connection, transaction, receiptId.Value) is not { TerminalOperationId: not null, EgaisSale: not null } paid
            || paid.Origin != session.Origin || paid.CashierId != session.User.Id)
        {
            throw new CashPaymentException(CashPaymentError.EgaisCancellationUnavailable);
        }

        var refund = ReadEgaisCardRefund(connection, transaction, paid.Id);
        if (refund is { Status: CardPaymentStatus.Approved or null })
        {
            return paid;
        }
        if (active?.Id != paid.Id)
        {
            throw new CashPaymentException(CashPaymentError.EgaisCancellationUnavailable);
        }
        if (refund is null)
        {
            if (HasEgaisCancellation(connection, transaction, paid.Id)
                || await session.ReadEgaisCashChequeAsync(paid, token).ConfigureAwait(false)
                    is not { Status: EgaisSaleChequeStatus.Signed, StockPosted: false, CancellationStatus: EgaisSaleChequeStatus.Unspecified }
                || !await device.IsEgaisDocumentUnissuedAsync(paid, token).ConfigureAwait(false))
            {
                throw new CashPaymentException(CashPaymentError.EgaisCancellationUnavailable);
            }
            WriteEgaisCancellationIntent(connection, transaction, paid);
        }

        // A new identifier is allowed only after a definite terminal refusal.
        using var start = CashSaleCommand(connection, transaction, """
            INSERT INTO cash_egais_card_refund(receipt_id, operation_id) VALUES ($receipt, $operation)
            ON CONFLICT(receipt_id) DO UPDATE SET operation_id = excluded.operation_id, status = NULL;
            """, ("$receipt", paid.Id.ToString()), ("$operation", Guid.CreateVersion7().ToString()));
        start.ExecuteNonQuery();
        transaction.Commit();
        return paid;
    }

    private async Task<CardPaymentStatus?> ProcessEgaisCardRefundAsync(CashReceipt receipt, ICardTerminal terminal, bool submit,
        CancellationToken token)
    {
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        var refund = ReadEgaisCardRefund(connection, transaction, receipt.Id)
            ?? throw new InvalidDataException("A saved card refund is missing.");
        if (refund.Status is not null)
        {
            return refund.Status;
        }
        var request = new CardPaymentRequest(refund.OperationId, receipt.Id, receipt.RegisterId,
            receipt.CardTotalKopecks, receipt.TerminalOperationId);
        var result = await terminal.FindAsync(request, token).ConfigureAwait(false);
        if (result is null && submit)
        {
            result = await terminal.PayAsync(request, token).ConfigureAwait(false);
        }
        if (result is null)
        {
            return null;
        }
        if (result.Request != request || !Enum.IsDefined(result.Status))
        {
            throw new InvalidDataException("The terminal response does not match the saved card refund.");
        }
        using var save = CashSaleCommand(connection, transaction,
            "UPDATE cash_egais_card_refund SET status = $status WHERE receipt_id = $receipt;",
            ("$status", (int)result.Status), ("$receipt", receipt.Id.ToString()));
        save.ExecuteNonQuery();
        transaction.Commit();
        return result.Status;
    }

    private static EgaisCardRefund? ReadEgaisCardRefund(SqliteConnection connection, SqliteTransaction transaction, Guid receipt)
    {
        using var query = CashSaleCommand(connection, transaction, """
            SELECT operation_id, status FROM cash_egais_card_refund WHERE receipt_id = $receipt;
            """, ("$receipt", receipt.ToString()));
        using var row = query.ExecuteReader();
        return row.Read() ? new EgaisCardRefund(Guid.Parse(row.GetString(0)), row.IsDBNull(1) ? null : (CardPaymentStatus)row.GetInt32(1)) : null;
    }

    private sealed record EgaisCardRefund(Guid OperationId, CardPaymentStatus? Status);
}

public sealed partial class RegisterSession
{
    public Task<EgaisCardRefundOutcome?> RefundUnfiscalizedEgaisCardSaleAsync(StockCache cache, Guid receiptId, IEgaisFiscalDevice device,
        ICardTerminal terminal, CancellationToken token)
    {
        if (IsOffline || _registerId == Guid.Empty)
        {
            throw new CashPaymentException(CashPaymentError.EgaisCancellationUnavailable);
        }
        return cache.RefundEgaisCardSaleAsync(this, receiptId, device, terminal, token);
    }

    public Task<EgaisCardRefundOutcome?> RecoverEgaisCardRefundAsync(StockCache cache, IEgaisFiscalDevice device,
        ICardTerminal terminal, CancellationToken token) =>
        IsOffline || _registerId == Guid.Empty ? Task.FromResult<EgaisCardRefundOutcome?>(null)
            : cache.RefundEgaisCardSaleAsync(this, null, device, terminal, token);
}

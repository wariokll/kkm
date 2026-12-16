using System.Text.Json;
using Retail.Inventory.V1;

namespace Retail.Register;

public enum EgaisCardAction { Check, Pay, Cancel }

public sealed partial class StockCache
{
    public CashReceipt? FindPendingEgaisCardSale(string origin, string cashierId)
    {
        using var connection = Open();
        if (ReadPendingEgaisPayment(connection, null)?.Receipt is not { TerminalOperationId: not null } receipt
            || receipt.Origin != origin || receipt.CashierId != cashierId || ReadCashReceipt(connection, null, receipt.Id) is not null
            || HasEgaisCancellation(connection, null, receipt.Id))
        {
            return null;
        }
        return receipt;
    }

    internal async Task<CardSaleOutcome> PayEgaisByCardAsync(RegisterSession session, SaleBasket basket, string warehouse,
        IEgaisFiscalDevice device, ICardTerminal terminal, string utm, CancellationToken token)
    {
        RequireSaleContext(basket, warehouse, session.User);
        if (basket.TotalKopecks <= 0)
        {
            throw new CashPaymentException(CashPaymentError.InvalidCardPayment);
        }
        if (await PrepareEgaisPaymentAsync(session, basket, warehouse, 0, card: true, device, utm, token).ConfigureAwait(false) is { } paid)
        {
            return new CardSaleOutcome(CardPaymentStatus.Approved, paid);
        }
        return await RecoverEgaisCardSaleAsync(session, device, terminal, EgaisCardAction.Pay, token, basket.ReceiptId).ConfigureAwait(false)
            ?? throw new CashPaymentException(CashPaymentError.EgaisPaymentPending);
    }

    internal async Task<CardSaleOutcome?> RecoverEgaisCardSaleAsync(RegisterSession session, IEgaisFiscalDevice device,
        ICardTerminal terminal, EgaisCardAction action, CancellationToken token, Guid? receiptId = null)
    {
        var known = await AuthorizePendingEgaisCardSaleAsync(session, receiptId, token).ConfigureAwait(false);
        if (known is null)
        {
            return null;
        }
        CardPaymentResult? result;
        using (var connection = Open())
        {
            using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
            durability.ExecuteNonQuery();
            using var transaction = connection.BeginTransaction(deferred: false);
            if (ReadCashReceipt(connection, transaction, known.Id) is { } paid)
            {
                return new CardSaleOutcome(CardPaymentStatus.Approved, paid);
            }
            if (ReadPendingEgaisPayment(connection, transaction) is not { } pending || pending.Receipt.Id != known.Id
                || HasEgaisCancellation(connection, transaction, known.Id))
            {
                return null;
            }
            var request = ToCardRequest(known);
            result = action == EgaisCardAction.Cancel
                ? await terminal.CancelAsync(request, token).ConfigureAwait(false)
                : await terminal.FindAsync(request, token).ConfigureAwait(false);
            if (result is null && action == EgaisCardAction.Pay)
            {
                if (await device.GetNextEgaisDocumentAsync(token).ConfigureAwait(false) != known.EgaisSale!.FiscalDocument)
                {
                    throw new CashPaymentException(CashPaymentError.EgaisDeviceBusy);
                }
                result = await terminal.PayAsync(request, token).ConfigureAwait(false);
            }
            if (result is null)
            {
                return null;
            }
            if (result.Request != request || !Enum.IsDefined(result.Status))
            {
                throw new InvalidDataException("The terminal response does not match the stored EGAIS sale.");
            }
            if (result.Status == CardPaymentStatus.Approved)
            {
                SaveAuthorizedEgaisPayment(connection, transaction, session, pending, known);
                transaction.Commit();
                return new CardSaleOutcome(result.Status, known);
            }

            await WriteEgaisCancellationIntentAsync(connection, transaction, known, device, token).ConfigureAwait(false);
            transaction.Commit();
        }

        var cancellation = await RecoverEgaisCashCancellationAsync(session, token).ConfigureAwait(false);
        if (cancellation is { Status: EgaisSaleChequeStatus.Cancelled })
        {
            return new CardSaleOutcome(result.Status, null);
        }
        throw new CashPaymentException(cancellation?.CancellationStatus is EgaisSaleChequeStatus.Unknown or EgaisSaleChequeStatus.Rejected
            ? CashPaymentError.EgaisOutcomeUnknown : CashPaymentError.EgaisPaymentPending);
    }

    private async Task<CashReceipt?> AuthorizePendingEgaisCardSaleAsync(RegisterSession session, Guid? receiptId, CancellationToken token)
    {
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (ReadPendingEgaisPayment(connection, transaction) is not { Receipt.TerminalOperationId: not null } pending)
        {
            return receiptId is { } id && ReadCashReceipt(connection, transaction, id) is { TerminalOperationId: not null } paid
                && paid.Origin == session.Origin && paid.CashierId == session.User.Id && paid.EgaisSale is not null ? paid : null;
        }
        var receipt = pending.Receipt;
        if (receipt.Origin != session.Origin || receipt.CashierId != session.User.Id
            || receiptId is { } expected && receipt.Id != expected || HasEgaisCancellation(connection, transaction, receipt.Id))
        {
            return null;
        }
        var signed = await RequireSignedEgaisSaleAsync(connection, transaction, session, pending, token).ConfigureAwait(false);
        if (!ReferenceEquals(receipt, signed))
        {
            using var save = CashSaleCommand(connection, transaction, "UPDATE pending_egais_sale SET receipt = $receipt WHERE receipt_id = $id;",
                ("$id", signed.Id.ToString()), ("$receipt", JsonSerializer.SerializeToUtf8Bytes(signed)));
            save.ExecuteNonQuery();
        }
        transaction.Commit();
        return signed;
    }
}

public sealed partial class RegisterSession
{
    public Task<CardSaleOutcome> PayEgaisByCardAsync(StockCache cache, SaleBasket basket, string warehouse,
        IEgaisFiscalDevice device, ICardTerminal terminal, string connection, CancellationToken token)
    {
        RequireEgaisBasket(basket);
        if (_registerId == Guid.Empty || string.IsNullOrWhiteSpace(connection))
        {
            throw new CashPaymentException(CashPaymentError.InvalidContext);
        }
        return cache.PayEgaisByCardAsync(this, basket, warehouse, device, terminal, connection, token);
    }

    public Task<CardSaleOutcome?> RecoverEgaisCardSaleAsync(StockCache cache, IEgaisFiscalDevice device, ICardTerminal terminal,
        EgaisCardAction action, CancellationToken token) =>
        IsOffline || _registerId == Guid.Empty ? Task.FromResult<CardSaleOutcome?>(null)
            : cache.RecoverEgaisCardSaleAsync(this, device, terminal, action, token);
}

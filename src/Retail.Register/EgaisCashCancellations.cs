using System.Text.Json;
using Microsoft.Data.Sqlite;
using Retail.Inventory.V1;

namespace Retail.Register;

public sealed partial class StockCache
{
    public bool HasPendingEgaisCancellation()
    {
        using var connection = Open();
        using var check = CashSaleCommand(connection, null, "SELECT 1 FROM cash_egais_cancellation WHERE completed = 0;");
        return check.ExecuteScalar() is not null;
    }

    internal async Task<EgaisSaleCheque> CancelEgaisCashSaleAsync(RegisterSession session, IEgaisFiscalDevice device, CancellationToken token)
    {
        using (var connection = Open())
        {
            using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
            durability.ExecuteNonQuery();
            using var transaction = connection.BeginTransaction(deferred: false);
            var pending = ReadPendingEgaisPayment(connection, transaction);
            if (pending is null || pending.Receipt.CashierId != session.User.Id || pending.Receipt.Origin != session.Origin)
            {
                throw new CashPaymentException(CashPaymentError.EgaisCancellationUnavailable);
            }
            var receipt = pending.Receipt;
            if (receipt.TerminalOperationId.HasValue)
            {
                throw new CashPaymentException(CashPaymentError.EgaisCancellationUnavailable);
            }
            if (!HasEgaisCancellation(connection, transaction, receipt.Id))
            {
                if (await session.ReadEgaisCashChequeAsync(receipt, token).ConfigureAwait(false)
                        is not { Status: EgaisSaleChequeStatus.Signed, StockPosted: false })
                {
                    throw new CashPaymentException(CashPaymentError.EgaisCancellationUnavailable);
                }
                await WriteEgaisCancellationIntentAsync(connection, transaction, receipt, device, token).ConfigureAwait(false);
            }
            transaction.Commit();
        }
        return await RecoverEgaisCashCancellationAsync(session, token).ConfigureAwait(false)
            ?? throw new CashPaymentException(CashPaymentError.EgaisCancellationUnavailable);
    }

    internal async Task<EgaisSaleCheque?> RecoverEgaisCashCancellationAsync(RegisterSession session, CancellationToken token,
        Guid? receiptId = null)
    {
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        var pending = ReadPendingEgaisPayment(connection, transaction);
        if (pending is null || pending.Receipt.CashierId != session.User.Id || pending.Receipt.Origin != session.Origin
            || receiptId is { } expected && pending.Receipt.Id != expected
            || !HasEgaisCancellation(connection, transaction, pending.Receipt.Id))
        {
            return null;
        }
        if (ReadEgaisCardRefund(connection, transaction, pending.Receipt.Id) is { Status: not CardPaymentStatus.Approved })
        {
            return null;
        }
        var cheque = await session.SendEgaisCashCancellationAsync(pending.Receipt, token).ConfigureAwait(false);
        if (cheque is { Status: EgaisSaleChequeStatus.Cancelled, CancellationStatus: EgaisSaleChequeStatus.Signed })
        {
            using var close = CashSaleCommand(connection, transaction, """
                UPDATE cash_egais_cancellation SET completed = 1, virtual_number = $number WHERE receipt_id = $id;
                """, ("$id", pending.Receipt.Id.ToString()), ("$number", cheque.CancellationDocumentNumber));
            close.ExecuteNonQuery();
            if (pending.HeldRevision is { } revision)
            {
                using var discard = CashSaleCommand(connection, transaction, """
                    UPDATE held_basket SET status = 'cancelled', lines = NULL, bonus_card = NULL, updated_at = $time
                    WHERE receipt_id = $id AND revision = $revision AND status = 'held';
                    """, ("$id", pending.Receipt.Id.ToString()), ("$revision", revision), ("$time", HeldTimestamp()));
                discard.ExecuteNonQuery();
            }
            DeletePendingEgaisSale(connection, transaction, pending.Receipt.Id);
            transaction.Commit();
        }
        return cheque;
    }

    private static async Task WriteEgaisCancellationIntentAsync(SqliteConnection connection, SqliteTransaction transaction, CashReceipt receipt,
        IEgaisFiscalDevice device, CancellationToken token)
    {
        if (ReadFiscalConfirmation(connection, transaction, receipt.Id) is not null
            || await device.GetNextEgaisDocumentAsync(token).ConfigureAwait(false) != receipt.EgaisSale!.FiscalDocument)
        {
            throw new CashPaymentException(CashPaymentError.EgaisCancellationUnavailable);
        }
        WriteEgaisCancellationIntent(connection, transaction, receipt);
    }

    private static void WriteEgaisCancellationIntent(SqliteConnection connection, SqliteTransaction transaction, CashReceipt receipt)
    {
        using var prepare = CashSaleCommand(connection, transaction, """
            INSERT INTO cash_egais_cancellation(receipt_id, receipt) VALUES ($id, $receipt);
            """, ("$id", receipt.Id.ToString()), ("$receipt", JsonSerializer.SerializeToUtf8Bytes(
                ReadCashReceipt(connection, transaction, receipt.Id) ?? receipt)));
        prepare.ExecuteNonQuery();
    }

    private static bool HasEgaisCancellation(SqliteConnection connection, SqliteTransaction? transaction, Guid receipt)
    {
        using var query = CashSaleCommand(connection, transaction, "SELECT 1 FROM cash_egais_cancellation WHERE receipt_id = $id;",
            ("$id", receipt.ToString()));
        return query.ExecuteScalar() is not null;
    }
}

public sealed partial class RegisterSession
{
    public Task<EgaisSaleCheque> CancelEgaisCashSaleAsync(StockCache cache, IEgaisFiscalDevice device, CancellationToken token)
    {
        if (IsOffline || _registerId == Guid.Empty)
        {
            throw new CashPaymentException(CashPaymentError.EgaisCancellationUnavailable);
        }
        return cache.CancelEgaisCashSaleAsync(this, device, token);
    }

    public Task<EgaisSaleCheque?> RecoverEgaisCashCancellationAsync(StockCache cache, CancellationToken token) =>
        IsOffline || _registerId == Guid.Empty ? Task.FromResult<EgaisSaleCheque?>(null) : cache.RecoverEgaisCashCancellationAsync(this, token);

    internal Task<EgaisSaleCheque?> ReadEgaisCashChequeAsync(CashReceipt receipt, CancellationToken token) =>
        FindEgaisSaleChequeAsync(new GetEgaisSaleChequeRequest
        {
            ReceiptId = receipt.Id.ToString(), RegisterId = receipt.RegisterId.ToString(), CacheEpoch = receipt.CatalogEpoch,
            ReservationId = receipt.EgaisSale!.ReservationId.ToString()
        }, token);

    internal Task<EgaisSaleCheque> SendEgaisCashCancellationAsync(CashReceipt receipt, CancellationToken token)
    {
        var egais = receipt.EgaisSale!;
        return _stock.CancelEgaisSaleChequeAsync(new CancelEgaisSaleChequeRequest
        {
            ReceiptId = receipt.Id.ToString(), RegisterId = receipt.RegisterId.ToString(), CacheEpoch = receipt.CatalogEpoch,
            ReservationId = egais.ReservationId.ToString(), FiscalRegisterNumber = egais.FiscalDocument.RegisterNumber,
            FiscalShiftNumber = egais.FiscalDocument.ShiftNumber, NextFiscalDocumentNumber = egais.FiscalDocument.DocumentNumber
        }, Headers, cancellationToken: token).ResponseAsync;
    }
}

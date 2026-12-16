using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Data.Sqlite;
using Retail.Inventory.V1;

namespace Retail.Register;

public sealed record EgaisReturnOutcome(EgaisSaleChequeStatus Status, CashReceipt? Receipt = null, CardPaymentStatus? TerminalStatus = null);

public sealed partial class StockCache
{
    public bool HasPendingEgaisReturn()
    {
        using var connection = Open();
        using var check = CashSaleCommand(connection, null, "SELECT 1 FROM pending_egais_return;");
        return check.ExecuteScalar() is not null;
    }

    public CashReceipt? FindPendingEgaisReturn(string origin, string cashierId)
    {
        using var connection = Open();
        var pending = ReadPendingEgaisReturn(connection, null);
        return pending?.Receipt.Origin == origin && pending.Receipt.CashierId == cashierId ? pending.Receipt : null;
    }

    internal async Task<CashReceipt> PrepareEgaisReturnAsync(RegisterSession session, Guid id, Guid original,
        IReadOnlyCollection<CashReturnQuantity> requested, IEgaisFiscalDevice device, CancellationToken token)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        return await CreateEgaisReturnAsync(connection, transaction, session, id, original, requested, device, token).ConfigureAwait(false);
    }

    private async Task<CashReceipt> CreateEgaisReturnAsync(SqliteConnection connection, SqliteTransaction transaction, RegisterSession session,
        Guid id, Guid originalId, IReadOnlyCollection<CashReturnQuantity> requested, IEgaisFiscalDevice device, CancellationToken token)
    {
        RequireNoPendingEgaisPayment(connection, transaction);
        RequireFreeEgaisFiscalSlot(connection, transaction);
        if (id.Version != 7 || ReadCashReceipt(connection, transaction, originalId) is not { EgaisSale: { } egais, OriginalReceiptId: null } original
            || original.Origin != session.Origin || original.RegisterId != ReadRegisterId(connection, transaction)
            || ReadFiscalConfirmation(connection, transaction, originalId) is null)
        {
            throw new CashReturnException(CashReturnError.OriginalUnavailable);
        }
        using var posted = CashSaleCommand(connection, transaction,
            "SELECT journal_sequence FROM cash_sale WHERE receipt_id = $id;", ("$id", original.Id.ToString()));
        if (posted.ExecuteScalar() is not long)
        {
            throw new CashReturnException(CashReturnError.OriginalUnavailable);
        }
        var catalog = ReadCatalogCursor(connection, transaction, session.Origin);
        if (!catalog.Ready || catalog.Epoch != original.CatalogEpoch)
        {
            throw new CashReturnException(CashReturnError.CatalogChanged);
        }

        var lines = CashReturnPricing.Source(original, ReadSavedReturns(connection, transaction, originalId)).Quote(requested).ToArray();
        if (!lines.Any(line => line.EgaisMarks is { Count: > 0 }))
        {
            throw new CashReturnException(CashReturnError.InvalidEgaisMarks);
        }
        var fiscal = await device.GetNextEgaisDocumentAsync(token).ConfigureAwait(false);
        if (fiscal.DeviceId != egais.FiscalDocument.DeviceId || fiscal.RegisterNumber != egais.FiscalDocument.RegisterNumber
            || fiscal.DocumentNumber <= egais.FiscalDocument.DocumentNumber)
        {
            throw new CashPaymentException(CashPaymentError.EgaisDeviceBusy);
        }
        var receipt = new CashReceipt(id, original.RegisterId, original.Origin, original.CatalogEpoch, original.WarehouseId,
            original.PriceTypeId, session.User.Id, session.User.Login, DateTimeOffset.UtcNow, lines, lines.Sum(line => line.TotalKopecks),
            lines.Sum(line => line.VatKopecks), 0, 0, fiscal.ShiftId, original.Id,
            TerminalOperationId: original.TerminalOperationId.HasValue ? id : null,
            OriginalTerminalOperationId: original.TerminalOperationId, EgaisSale: new CashEgaisSale(Guid.Empty, fiscal));
        if (receipt.CashTotalKopecks > 0)
        {
            var actor = new FiscalOperator(Guid.Parse(session.User.Id), session.User.Login);
            var drawer = await device.ReadDrawerBalanceAsync(fiscal.ShiftId, actor, token).ConfigureAwait(false);
            if (receipt.CashTotalKopecks + ReadReservedRefunds(connection, transaction, fiscal.ShiftId) > drawer)
            {
                throw new FiscalShiftException(FiscalShiftError.InsufficientDrawerCash);
            }
        }
        return receipt;
    }

    internal async Task<EgaisReturnOutcome> SaveEgaisReturnAsync(RegisterSession session, CashReceipt draft, RegisterReturnApproval approval,
        IEgaisFiscalDevice device, ICardTerminal terminal, CancellationToken token)
    {
        using (var connection = Open())
        {
            using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
            durability.ExecuteNonQuery();
            using var transaction = connection.BeginTransaction(deferred: false);
            if (ReadCashReceipt(connection, transaction, draft.Id) is { } saved)
            {
                RequireCashReturnApproval(saved, approval);
                if (saved.CashierId != session.User.Id || saved.Origin != session.Origin || saved.EgaisSale is null)
                {
                    throw new CashReturnException(CashReturnError.Conflict);
                }
                return QueuedEgaisReturn(saved);
            }
            if (ReadPendingEgaisReturn(connection, transaction) is { } pending)
            {
                if (pending.Receipt.Id != draft.Id || pending.Receipt.Origin != session.Origin || pending.Receipt.CashierId != session.User.Id
                    || !pending.Approval.Equals(approval))
                {
                    throw new CashPaymentException(CashPaymentError.EgaisPaymentPending);
                }
                RequireCashReturnApproval(draft, approval);
            }
            else
            {
                if (draft.OriginalReceiptId is not { } original || draft.EgaisSale is null)
                {
                    throw new CashReturnException(CashReturnError.OriginalUnavailable);
                }
                var lines = draft.Lines.Select(line => new CashReturnQuantity(line.Product.Id, line.QuantityMilli, line.EgaisMarks)).ToArray();
                var current = await CreateEgaisReturnAsync(connection, transaction, session, draft.Id, original, lines, device, token)
                    .ConfigureAwait(false);
                if (current.EgaisSale?.FiscalDocument != draft.EgaisSale.FiscalDocument)
                {
                    throw new CashPaymentException(CashPaymentError.EgaisDeviceBusy);
                }
                RequireCashReturnApproval(current, approval);
                using var start = CashSaleCommand(connection, transaction, """
                    INSERT INTO pending_egais_return(singleton, receipt_id, shift_id, receipt, approval, terminal_operation_id)
                    VALUES (1, $id, $shift, $receipt, $approval, $bank);
                    """, ("$id", current.Id.ToString()), ("$shift", current.ShiftId!.Value.ToString()),
                    ("$receipt", JsonSerializer.SerializeToUtf8Bytes(current)), ("$approval", approval.ToByteArray()),
                    ("$bank", (object?)current.TerminalOperationId?.ToString() ?? DBNull.Value));
                start.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        return await ContinueEgaisReturnAsync(session, device, terminal, submitTerminal: true, token, draft.Id).ConfigureAwait(false)
            ?? throw new CashPaymentException(CashPaymentError.EgaisPaymentPending);
    }

    internal async Task<EgaisReturnOutcome?> ContinueEgaisReturnAsync(RegisterSession session, IEgaisFiscalDevice device, ICardTerminal terminal,
        bool submitTerminal, CancellationToken token, Guid? receiptId = null)
    {
        if (submitTerminal)
        {
            PrepareEgaisTerminalRetry(session, receiptId);
        }
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        var pending = ReadPendingEgaisReturn(connection, transaction);
        if (pending is null || pending.Receipt.Origin != session.Origin || pending.Receipt.CashierId != session.User.Id
            || receiptId is { } expected && pending.Receipt.Id != expected)
        {
            return receiptId is { } id && ReadCashReceipt(connection, transaction, id) is { EgaisSale: not null, OriginalReceiptId: not null } posted
                && posted.CashierId == session.User.Id && posted.Origin == session.Origin ? QueuedEgaisReturn(posted) : null;
        }
        var receipt = pending.Receipt;
        if (ReadCashReceipt(connection, transaction, receipt.Id) is { } existing)
        {
            return QueuedEgaisReturn(existing);
        }

        var request = receipt.ToReturnRequest(pending.Approval.Id);
        EgaisReturnCheque cheque;
        try
        {
            cheque = await session.SendEgaisReturnChequeAsync(request, token).ConfigureAwait(false);
        }
        catch (RpcException problem) when (problem.StatusCode is StatusCode.InvalidArgument or StatusCode.FailedPrecondition
            or StatusCode.AlreadyExists or StatusCode.NotFound or StatusCode.PermissionDenied)
        {
            if (await session.FindEgaisReturnChequeAsync(request, token).ConfigureAwait(false) is null)
            {
                DeletePendingEgaisReturn(connection, transaction, receipt.Id);
                transaction.Commit();
            }
            throw;
        }
        if (cheque.Status == EgaisSaleChequeStatus.Rejected)
        {
            DeletePendingEgaisReturn(connection, transaction, receipt.Id);
            transaction.Commit();
            return new EgaisReturnOutcome(cheque.Status);
        }
        if (cheque is not { Status: EgaisSaleChequeStatus.Signed, Signature.Length: > 0, VerificationUrl.Length: > 0 })
        {
            return new EgaisReturnOutcome(cheque.Status);
        }

        if (pending.TerminalOperationId is { } operation)
        {
            if (pending.TerminalStatus is { } refusal)
            {
                return new EgaisReturnOutcome(cheque.Status, TerminalStatus: refusal);
            }
            var bankRequest = ToCardRequest(receipt) with { OperationId = operation };
            var result = await terminal.FindAsync(bankRequest, token).ConfigureAwait(false);
            if (result is null && submitTerminal)
            {
                await RequireEgaisReturnSlotAsync(receipt, device, token).ConfigureAwait(false);
                result = await terminal.PayAsync(bankRequest, token).ConfigureAwait(false);
            }
            if (result is null)
            {
                return new EgaisReturnOutcome(cheque.Status);
            }
            if (result.Request != bankRequest || !Enum.IsDefined(result.Status))
            {
                throw new InvalidDataException("The terminal response does not match the stored EGAIS return.");
            }
            if (result.Status != CardPaymentStatus.Approved)
            {
                using var decline = CashSaleCommand(connection, transaction,
                    "UPDATE pending_egais_return SET terminal_status = $status WHERE receipt_id = $id;",
                    ("$status", (int)result.Status), ("$id", receipt.Id.ToString()));
                decline.ExecuteNonQuery();
                transaction.Commit();
                return new EgaisReturnOutcome(cheque.Status, TerminalStatus: result.Status);
            }
            receipt = receipt with { EgaisTerminalOperationId = operation == receipt.Id ? null : operation };
        }
        else
        {
            await RequireEgaisReturnSlotAsync(receipt, device, token).ConfigureAwait(false);
        }
        receipt = receipt with { EgaisSale = receipt.EgaisSale! with { Signature = cheque.Signature, VerificationUrl = cheque.VerificationUrl } };
        WriteApprovedReturn(connection, transaction, receipt, pending.Approval, session);
        transaction.Commit();
        return QueuedEgaisReturn(receipt);
    }

    private void PrepareEgaisTerminalRetry(RegisterSession session, Guid? receiptId)
    {
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (ReadPendingEgaisReturn(connection, transaction) is { TerminalStatus: CardPaymentStatus.Declined or CardPaymentStatus.Cancelled } pending
            && pending.Receipt.Origin == session.Origin && pending.Receipt.CashierId == session.User.Id
            && (receiptId is null || pending.Receipt.Id == receiptId))
        {
            using var retry = CashSaleCommand(connection, transaction, """
                UPDATE pending_egais_return SET terminal_operation_id = $operation, terminal_status = NULL WHERE receipt_id = $id;
                """, ("$id", pending.Receipt.Id.ToString()), ("$operation", Guid.CreateVersion7().ToString()));
            retry.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    private static async Task RequireEgaisReturnSlotAsync(CashReceipt receipt, IEgaisFiscalDevice device, CancellationToken token)
    {
        if (await device.GetNextEgaisDocumentAsync(token).ConfigureAwait(false) != receipt.EgaisSale!.FiscalDocument)
        {
            throw new CashPaymentException(CashPaymentError.EgaisDeviceBusy);
        }
    }

    private static EgaisReturnOutcome QueuedEgaisReturn(CashReceipt receipt) => new(EgaisSaleChequeStatus.Signed, receipt,
        receipt.TerminalOperationId.HasValue ? CardPaymentStatus.Approved : null);

    private static PendingEgaisReturn? ReadPendingEgaisReturn(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var query = CashSaleCommand(connection, transaction, """
            SELECT receipt, approval, terminal_operation_id, terminal_status FROM pending_egais_return;
            """);
        using var row = query.ExecuteReader();
        return row.Read() ? new PendingEgaisReturn(JsonSerializer.Deserialize<CashReceipt>(row.GetFieldValue<byte[]>(0))!,
            RegisterReturnApproval.Parser.ParseFrom(row.GetFieldValue<byte[]>(1)), row.IsDBNull(2) ? null : Guid.Parse(row.GetString(2)),
            row.IsDBNull(3) ? null : (CardPaymentStatus)row.GetInt32(3)) : null;
    }

    private static void DeletePendingEgaisReturn(SqliteConnection connection, SqliteTransaction transaction, Guid id)
    {
        using var remove = CashSaleCommand(connection, transaction, "DELETE FROM pending_egais_return WHERE receipt_id = $id;",
            ("$id", id.ToString()));
        remove.ExecuteNonQuery();
    }

    private sealed record PendingEgaisReturn(CashReceipt Receipt, RegisterReturnApproval Approval, Guid? TerminalOperationId,
        CardPaymentStatus? TerminalStatus);
}

public sealed partial class RegisterSession
{
    public Task<CashReceipt> PrepareEgaisReturnAsync(StockCache cache, Guid id, Guid original,
        IReadOnlyCollection<CashReturnQuantity> requested, IEgaisFiscalDevice device, CancellationToken token)
    {
        RequireOnlineEgaisReturn();
        return cache.PrepareEgaisReturnAsync(this, id, original, requested, device, token);
    }

    public Task<EgaisReturnOutcome> SaveEgaisReturnAsync(StockCache cache, CashReceipt draft, RegisterReturnApproval approval,
        IEgaisFiscalDevice device, ICardTerminal terminal, CancellationToken token)
    {
        RequireOnlineEgaisReturn();
        return cache.SaveEgaisReturnAsync(this, draft, approval, device, terminal, token);
    }

    public Task<EgaisReturnOutcome?> RecoverEgaisReturnAsync(StockCache cache, IEgaisFiscalDevice device, ICardTerminal terminal,
        bool submitTerminal, CancellationToken token, Guid? receiptId = null) =>
        IsOffline || _registerId == Guid.Empty ? Task.FromResult<EgaisReturnOutcome?>(null)
            : cache.ContinueEgaisReturnAsync(this, device, terminal, submitTerminal, token, receiptId);

    private void RequireOnlineEgaisReturn()
    {
        if (IsOffline || _registerId == Guid.Empty || !CanUseRegister(User))
        {
            throw new CashPaymentException(CashPaymentError.InvalidContext);
        }
    }

    internal Task<EgaisReturnCheque> SendEgaisReturnChequeAsync(SubmitRegisterReturnRequest request, CancellationToken token) =>
        _stock.SubmitEgaisReturnChequeAsync(request, Headers, cancellationToken: token).ResponseAsync;

    internal async Task<EgaisReturnCheque?> FindEgaisReturnChequeAsync(SubmitRegisterReturnRequest request, CancellationToken token)
    {
        try
        {
            return await _stock.GetEgaisReturnChequeAsync(new GetEgaisReturnChequeRequest
            {
                ReceiptId = request.ReceiptId, RegisterId = request.RegisterId, CacheEpoch = request.CacheEpoch
            }, Headers, cancellationToken: token).ResponseAsync.ConfigureAwait(false);
        }
        catch (RpcException problem) when (problem.StatusCode == StatusCode.NotFound)
        {
            return null;
        }
    }
}

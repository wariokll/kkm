using Google.Protobuf;
using Grpc.Core;
using Microsoft.Data.Sqlite;
using Retail.Inventory.V1;

namespace Retail.Register;

public sealed partial class RegisterSession
{
    public Task<MarkedFiscalCancellation> CancelMarkedCashSaleAsync(StockCache cache, Guid receiptId, IMarkingFiscalDevice device,
        CancellationToken token)
    {
        if (IsOffline || _registerId == Guid.Empty || !CanUseRegister(User))
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Connect the register to cancel a marked sale."));
        }
        return cache.CancelMarkedCashSaleAsync(this, receiptId, device, token);
    }

    internal async Task SendMarkedCancellationAsync(CancelMarkedSaleRequest request, CancellationToken token)
    {
        if (request.RegisterId != _registerId.ToString())
        {
            throw new InvalidDataException("A marked cancellation belongs to another register.");
        }
        var reply = await _stock.CancelMarkedSaleAsync(request, Headers, cancellationToken: token).ResponseAsync.ConfigureAwait(false);
        if (reply.ReceiptId != request.ReceiptId)
        {
            throw new InvalidDataException("The acknowledgement does not match the marked cancellation.");
        }
    }
}

public sealed partial class StockCache
{
    public Guid? FindMarkedCancellationCandidate(string origin, string cashierId)
    {
        using var connection = Open();
        return FindPendingMarkedCancellation(connection, origin, cashierId) ?? FindUnfiscalizedMarkedReceipt(connection, origin, cashierId);
    }

    public bool IsMarkedCancellationComplete(string origin, string cashierId, Guid receipt)
    {
        using var connection = Open();
        using var query = CashSaleCommand(connection, null, """
            SELECT 1 FROM cash_marked_cancellation
            WHERE receipt_id = $id AND server = $server AND cashier_id = $cashier AND completed = 1;
            """, ("$id", receipt.ToString()), ("$server", origin), ("$cashier", cashierId));
        return query.ExecuteScalar() is not null;
    }

    private static Guid? FindUnfiscalizedMarkedReceipt(SqliteConnection connection, string origin, string cashierId)
    {
        using var query = CashSaleCommand(connection, null, """
            SELECT s.receipt_id FROM cash_sale AS s
            JOIN cash_sale_fiscal AS f ON f.receipt_id = s.receipt_id
            WHERE s.server = $server AND s.cashier_id = $cashier AND s.journal_sequence IS NULL AND f.confirmation IS NULL
                AND s.return_of IS NULL AND json_extract(CAST(s.receipt AS TEXT), '$.Marking') IS NOT NULL
                AND NOT EXISTS (SELECT 1 FROM cash_marked_cancellation c WHERE c.receipt_id = s.receipt_id)
            UNION ALL
            SELECT p.receipt_id FROM pending_marking_cash_sale AS p JOIN held_basket AS b ON b.receipt_id = p.receipt_id
            WHERE b.server = $server AND b.cashier_id = $cashier
                AND NOT EXISTS (SELECT 1 FROM cash_marked_cancellation c WHERE c.receipt_id = p.receipt_id)
            ORDER BY 1 LIMIT 1;
            """, ("$server", origin), ("$cashier", cashierId));
        return query.ExecuteScalar() is string id ? Guid.Parse(id) : null;
    }

    private static Guid? FindPendingMarkedCancellation(SqliteConnection connection, string origin, string cashier)
    {
        using var query = CashSaleCommand(connection, null, """
            SELECT receipt_id FROM cash_marked_cancellation
            WHERE server = $server AND cashier_id = $cashier AND completed = 0 ORDER BY receipt_id LIMIT 1;
            """, ("$server", origin), ("$cashier", cashier));
        return query.ExecuteScalar() is string id ? Guid.Parse(id) : null;
    }

    internal async Task<MarkedFiscalCancellation> CancelMarkedCashSaleAsync(RegisterSession session, Guid id, IMarkingFiscalDevice device,
        CancellationToken token)
    {
        using (var connection = Open())
        {
            using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
            durability.ExecuteNonQuery();
            using var transaction = connection.BeginTransaction(deferred: false);
            if (ReadMarkedCancellation(connection, transaction, session, id) is null)
            {
                var saved = ReadCashReceipt(connection, transaction, id);
                var intent = ReadMarkedCashIntent(connection, transaction, id);
                var receipt = saved is { Marking: not null, OriginalReceiptId: null } ? saved : intent?.Receipt;
                var deviceId = receipt?.Marking?.DeviceId ?? intent?.Device;
                if (receipt is null || receipt.Origin != session.Origin || receipt.CashierId != session.User.Id
                    || receipt.RegisterId != ReadRegisterId(connection, transaction) || receipt.ShiftId is not { } shift || deviceId is null)
                {
                    throw new RpcException(new Status(StatusCode.FailedPrecondition, "The register has no marked receipt for this cashier."));
                }
                if (ReadFiscalConfirmation(connection, transaction, id) is not null)
                {
                    return MarkedFiscalCancellation.Fiscalized;
                }
                var result = await device.CancelMarkedReceiptAsync(id, deviceId.Value, shift, token).ConfigureAwait(false);
                if (result != MarkedFiscalCancellation.Cancelled)
                {
                    return result;
                }

                var request = new CancelMarkedSaleRequest
                {
                    ReceiptId = id.ToString(), RegisterId = receipt.RegisterId.ToString(), CacheEpoch = receipt.CatalogEpoch,
                    FiscalDeviceId = deviceId.Value.ToString(), FiscalShiftId = shift.ToString(),
                    AuthorizationId = receipt.Marking?.Id.ToString() ?? ""
                };
                using var prepare = CashSaleCommand(connection, transaction, """
                    INSERT INTO cash_marked_cancellation(receipt_id, server, cashier_id, shift_id, request)
                    VALUES ($id, $server, $cashier, $shift, $request);
                    """, ("$id", request.ReceiptId), ("$server", receipt.Origin), ("$cashier", receipt.CashierId),
                    ("$shift", request.FiscalShiftId), ("$request", request.ToByteArray()));
                prepare.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        await DeliverMarkedCancellationAsync(session, id, token).ConfigureAwait(false);
        return MarkedFiscalCancellation.Cancelled;
    }

    internal async Task RecoverMarkedCancellationsAsync(RegisterSession session, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            using var connection = Open();
            if (FindPendingMarkedCancellation(connection, session.Origin, session.User.Id) is not { } id)
            {
                return;
            }
            await DeliverMarkedCancellationAsync(session, id, token).ConfigureAwait(false);
        }
    }

    private async Task DeliverMarkedCancellationAsync(RegisterSession session, Guid id, CancellationToken token)
    {
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (ReadMarkedCancellation(connection, transaction, session, id) is not { } cancellation)
        {
            throw new InvalidDataException("The marked cancellation has no local confirmation.");
        }
        if (!cancellation.Completed)
        {
            await session.SendMarkedCancellationAsync(cancellation.Request, token).ConfigureAwait(false);
            using var finish = CashSaleCommand(connection, transaction, """
                UPDATE cash_marked_cancellation SET completed = 1 WHERE receipt_id = $id;
                UPDATE held_basket SET status = 'cancelled', lines = NULL, bonus_card = NULL, updated_at = $time
                WHERE receipt_id = $id AND status IN ('held', 'paid');
                """, ("$id", id.ToString()), ("$time", HeldTimestamp()));
            finish.ExecuteNonQuery();
            DropMarkedCashIntent(connection, transaction, id);
        }
        transaction.Commit();
    }

    private static (CancelMarkedSaleRequest Request, bool Completed)? ReadMarkedCancellation(SqliteConnection connection,
        SqliteTransaction transaction, RegisterSession session, Guid id)
    {
        using var query = CashSaleCommand(connection, transaction, """
            SELECT server, cashier_id, request, completed FROM cash_marked_cancellation WHERE receipt_id = $id;
            """, ("$id", id.ToString()));
        using var row = query.ExecuteReader();
        if (!row.Read())
        {
            return null;
        }
        if (row.GetString(0) != session.Origin || row.GetString(1) != session.User.Id)
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "The marked cancellation belongs to another cashier."));
        }
        return (CancelMarkedSaleRequest.Parser.ParseFrom(row.GetFieldValue<byte[]>(2)), row.GetBoolean(3));
    }

    private static bool HasMarkedCancellation(SqliteConnection connection, SqliteTransaction? transaction, Guid id)
    {
        using var query = CashSaleCommand(connection, transaction,
            "SELECT 1 FROM cash_marked_cancellation WHERE receipt_id = $id;", ("$id", id.ToString()));
        return query.ExecuteScalar() is not null;
    }
}

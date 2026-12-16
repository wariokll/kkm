using System.Text.Json;
using Grpc.Core;
using Microsoft.Data.Sqlite;
using Retail.Inventory.V1;

namespace Retail.Register;

public sealed record CashMarkingAuthorization(Guid Id, Guid DeviceId);

public interface IMarkingFiscalDevice : IFiscalShiftDevice
{
    Task<FiscalShift?> GetOpenShiftForMarkedPaymentAsync(CancellationToken token) => GetOpenShiftForPaymentAsync(token);
    Task<MarkedFiscalCancellation> CancelMarkedReceiptAsync(Guid receiptId, Guid deviceId, Guid shiftId, CancellationToken token);
}

public enum MarkedFiscalCancellation
{
    Unknown,
    Cancelled,
    Fiscalized
}

public sealed class MarkingSaleRejectedException(string reason) : Exception(reason)
{
    public string Reason { get; } = reason;
}

public sealed partial class RegisterSession
{
    private readonly SemaphoreSlim _markedCashCheckout = new(1, 1);

    private async Task<CashReceipt> SaveMarkedCashSaleAsync(StockCache cache, SaleBasket basket, string warehouse,
        long cashReceived, IFiscalShiftDevice device, CancellationToken token)
    {
        if (device is not IMarkingFiscalDevice marked || _registerId == Guid.Empty || basket.Origin != Origin)
        {
            throw new CashPaymentException(CashPaymentError.MarkingVerificationRequired);
        }
        if (IsOffline)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "Marked checkout requires the server."));
        }

        await _markedCashCheckout.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await cache.SaveMarkedCashSaleAsync(this, basket, warehouse, cashReceived, marked, token).ConfigureAwait(false);
        }
        finally
        {
            _markedCashCheckout.Release();
        }
    }

    internal Task<PrepareMarkedSaleReply> PrepareMarkedSaleAsync(PrepareMarkedSaleRequest request, CancellationToken token) =>
        _stock.PrepareMarkedSaleAsync(request, Headers, cancellationToken: token).ResponseAsync;
}

public sealed partial class StockCache
{
    internal async Task<CashReceipt> SaveMarkedCashSaleAsync(RegisterSession session, SaleBasket basket, string warehouse,
        long received, IMarkingFiscalDevice device, CancellationToken token)
    {
        RequireSaleContext(basket, warehouse, session.User);
        if (basket.BonusCard is not null)
        {
            throw new CashPaymentException(CashPaymentError.MarkingCashOnly);
        }
        if (received < basket.TotalKopecks)
        {
            throw new CashPaymentException(CashPaymentError.InsufficientCash);
        }

        using (var lookup = Open())
        {
            RequireMarkedCashSaleNotCancelled(lookup, null, basket.ReceiptId);
            if (ReadCashReceipt(lookup, null, basket.ReceiptId) is { } paid)
            {
                RequireSameMarkedCashSale(paid, basket, session, warehouse, received);
                return paid;
            }
        }
        if (basket.Held is null)
        {
            HoldBasket(basket, warehouse, session.User);
        }

        var intent = await BeginMarkedCashSaleAsync(session, basket, warehouse, received, device, token).ConfigureAwait(false);
        var request = PrepareMarkingRequest(intent.Receipt, intent.Device);
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        RequireMarkedCashSaleNotCancelled(connection, transaction, intent.Receipt.Id);
        if (ReadCashReceipt(connection, transaction, intent.Receipt.Id) is { } existing)
        {
            RequireSameMarkedCashSale(existing, basket, session, warehouse, received);
            return existing;
        }
        if (ReadMarkedCashIntent(connection, transaction, intent.Receipt.Id) is not { } pending
            || !PrepareMarkingRequest(pending.Receipt, pending.Device).Equals(request))
        {
            throw new CashPaymentException(CashPaymentError.ReceiptConflict);
        }

        PrepareMarkedSaleReply authorized;
        try
        {
            authorized = await session.PrepareMarkedSaleAsync(request, token).ConfigureAwait(false);
        }
        catch (RpcException problem) when (problem.StatusCode is StatusCode.InvalidArgument or StatusCode.FailedPrecondition
            or StatusCode.NotFound or StatusCode.Aborted)
        {
            DropMarkedCashIntent(connection, transaction, intent.Receipt.Id);
            transaction.Commit();
            throw;
        }
        if (authorized.RejectionReason.Length > 0)
        {
            DropMarkedCashIntent(connection, transaction, intent.Receipt.Id);
            transaction.Commit();
            throw new MarkingSaleRejectedException(authorized.RejectionReason);
        }

        var receipt = ApplyMarkingAuthorization(intent, request, authorized);
        MarkHeldBasketPaid(connection, transaction, basket);
        WriteCashReceipt(connection, transaction, receipt, JsonSerializer.SerializeToUtf8Bytes(receipt));
        DropMarkedCashIntent(connection, transaction, receipt.Id);
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        return receipt;
    }

    private async Task<MarkedCashIntent> BeginMarkedCashSaleAsync(RegisterSession session, SaleBasket basket, string warehouse,
        long received, IMarkingFiscalDevice device, CancellationToken token)
    {
        using var connection = Open();
        using var durability = CashSaleCommand(connection, null, "PRAGMA synchronous=FULL;");
        durability.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        RequireMarkedCashSaleNotCancelled(connection, transaction, basket.ReceiptId);
        var shift = await device.GetOpenShiftForMarkedPaymentAsync(token).ConfigureAwait(false)
            ?? throw new FiscalShiftException(FiscalShiftError.NoOpenShift);
        if (ReadMarkedCashIntent(connection, transaction, basket.ReceiptId) is { } pending)
        {
            RequireSameMarkedCashSale(pending.Receipt, basket, session, warehouse, received);
            if (pending.Receipt.ShiftId != shift.Id || pending.Device != shift.DeviceId)
            {
                throw new FiscalShiftException(FiscalShiftError.DifferentShift);
            }
            return pending;
        }

        RequireNoPendingEgaisPayment(connection, transaction);
        var ageCheck = RequireCurrentSaleCatalog(connection, transaction, basket, session.User.Id, permitMarking: true);
        var receipt = new CashReceipt(basket.ReceiptId, ReadRegisterId(connection, transaction), basket.Origin,
            basket.CatalogEpoch, warehouse, basket.PriceTypeId, session.User.Id, session.User.Login, DateTimeOffset.UtcNow,
            basket.Lines.ToArray(), basket.TotalKopecks, basket.VatKopecks, received, received - basket.TotalKopecks, shift.Id,
            AgeVerification: ageCheck, IncludeAgeEvidenceInSync: ageCheck is not null);
        var intent = new MarkedCashIntent(receipt, shift.DeviceId);
        using var insert = CashSaleCommand(connection, transaction, """
            INSERT INTO pending_marking_cash_sale(receipt_id, shift_id, intent)
            SELECT $receipt, $shift, $intent FROM held_basket
            WHERE receipt_id = $receipt AND status = 'held' AND revision = $revision
                AND NOT EXISTS (SELECT 1 FROM pending_card_sale WHERE receipt_id = $receipt);
            """, ("$receipt", receipt.Id.ToString()), ("$shift", shift.Id.ToString()),
            ("$intent", JsonSerializer.SerializeToUtf8Bytes(intent)), ("$revision", basket.Held!.Revision));
        if (insert.ExecuteNonQuery() != 1)
        {
            throw new CashPaymentException(CashPaymentError.HeldBasketChanged);
        }
        transaction.Commit();
        return intent;
    }

    private static PrepareMarkedSaleRequest PrepareMarkingRequest(CashReceipt receipt, Guid device)
    {
        var request = new PrepareMarkedSaleRequest
        {
            Sale = receipt.ToSaleRequest(), FiscalDeviceId = device.ToString(), FiscalShiftId = receipt.ShiftId!.Value.ToString()
        };
        request.Marks.AddRange(receipt.Lines.SelectMany(line => (line.MarkingCodes ?? []).Select(mark =>
            new RegisterMarkingCode { ProductId = line.Product.Id, DataMatrix = mark.Code })));
        return request;
    }

    private static CashReceipt ApplyMarkingAuthorization(MarkedCashIntent intent, PrepareMarkedSaleRequest request,
        PrepareMarkedSaleReply authorized)
    {
        if (!Guid.TryParseExact(authorized.AuthorizationId, "D", out var id) || id == Guid.Empty
            || !request.Marks.SequenceEqual(authorized.Marks.Select(mark => mark.Scan))
            || authorized.Marks.Any(mark => mark.ProductGroup <= 0 || !Guid.TryParse(mark.RequestId, out var check) || check == Guid.Empty
                || mark.RequestTimestampMilliseconds <= 0))
        {
            throw new InvalidDataException("The server did not authorize every marking code in the receipt.");
        }

        var checksByProduct = authorized.Marks.ToLookup(mark => mark.Scan.ProductId, StringComparer.Ordinal);
        var lines = intent.Receipt.Lines.Select(line => line.MarkingCodes is null ? line : line with
        {
            MarkingCodes = checksByProduct[line.Product.Id].Select(mark => new BasketMarkingCode(mark.Scan.DataMatrix,
                mark.ProductGroup, mark.RequestId, mark.RequestTimestampMilliseconds)).ToArray()
        }).ToArray();
        return intent.Receipt with { Lines = lines, Marking = new CashMarkingAuthorization(id, intent.Device) };
    }

    private static void RequireSameMarkedCashSale(CashReceipt receipt, SaleBasket basket, RegisterSession session,
        string warehouse, long received)
    {
        var compared = receipt with
        {
            Origin = session.Origin, WarehouseId = warehouse, CashierId = session.User.Id,
            CatalogEpoch = basket.CatalogEpoch, PriceTypeId = basket.PriceTypeId, Lines = basket.Lines.ToArray()
        };
        if (receipt.CashReceivedKopecks != received || receipt.Origin != compared.Origin || receipt.CashierId != compared.CashierId
            || !PrepareMarkingRequest(receipt, Guid.Empty).Equals(PrepareMarkingRequest(compared, Guid.Empty)))
        {
            throw new CashPaymentException(CashPaymentError.ReceiptConflict);
        }
    }

    private static MarkedCashIntent? ReadMarkedCashIntent(SqliteConnection connection, SqliteTransaction transaction, Guid id)
    {
        using var query = CashSaleCommand(connection, transaction,
            "SELECT intent FROM pending_marking_cash_sale WHERE receipt_id = $id;", ("$id", id.ToString()));
        return query.ExecuteScalar() is byte[] body ? JsonSerializer.Deserialize<MarkedCashIntent>(body) : null;
    }

    private static void DropMarkedCashIntent(SqliteConnection connection, SqliteTransaction transaction, Guid receipt)
    {
        using var remove = CashSaleCommand(connection, transaction,
            "DELETE FROM pending_marking_cash_sale WHERE receipt_id = $id;", ("$id", receipt.ToString()));
        remove.ExecuteNonQuery();
    }

    private static void RequireMarkedCashSaleNotCancelled(SqliteConnection connection, SqliteTransaction? transaction, Guid receipt)
    {
        if (HasMarkedCancellation(connection, transaction, receipt))
        {
            throw new CashPaymentException(CashPaymentError.MarkedReceiptCancelled);
        }
    }

    private sealed record MarkedCashIntent(CashReceipt Receipt, Guid Device);
}

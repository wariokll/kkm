using Grpc.Core;
using Retail.Marking;
using Retail.Marking.V1;
using MarkingApi = Retail.Marking.V1.Marking;

namespace Retail.Register;

public sealed record RegisterMarkingScan(BasketLine? Line, string RejectionReason);

public sealed partial class RegisterSession
{
    public async Task<RegisterMarkingScan> ScanMarkingCodeAsync(SaleBasket basket, string input, CancellationToken token)
    {
        if (IsOffline)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "Marking verification requires a server connection."));
        }
        if (basket.Origin != Origin || basket.WarehouseId is null || !CanUseRegister(User)
            || (basket.Held is { } held && held.CashierId != User.Id))
        {
            throw new BasketException(BasketError.InvalidHeldBasket);
        }

        var scan = input.TrimEnd('\r', '\n');
        if (scan.StartsWith("]d2", StringComparison.Ordinal))
        {
            scan = scan[3..];
        }
        if (!MarkingDataMatrix.TryGetGtin(scan, out var gtin))
        {
            throw new BasketException(BasketError.MarkingCodeInvalid);
        }

        var receiptId = basket.ReceiptId;
        await basket.MarkingScanGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (receiptId != basket.ReceiptId)
            {
                throw new BasketException(BasketError.HeldBasketChanged);
            }
            var (epoch, product) = basket.ResolveMarkingScan(gtin, scan);
            var request = new CheckMarkingCodesRequest { Codes = { new MarkingCode { ProductId = product.Id, DataMatrix = scan } } };
            var reply = await new MarkingApi.MarkingClient(_channel).CheckCodesAsync(request, Headers, cancellationToken: token)
                .ResponseAsync.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (receiptId != basket.ReceiptId)
            {
                throw new BasketException(BasketError.HeldBasketChanged);
            }
            if (reply.Checks.Count != 1)
            {
                throw IncompleteResult();
            }

            var check = reply.Checks[0];
            if (check.Status == MarkingCheckStatus.Rejected && check.Reason.Length > 0)
            {
                return new RegisterMarkingScan(null, check.Reason);
            }
            if (check.Status != MarkingCheckStatus.Passed || check.Reason.Length != 0
                || !Guid.TryParse(check.RequestId, out var requestId) || requestId == Guid.Empty
                || check.RequestTimestampMilliseconds <= 0 || check.ProductGroup <= 0)
            {
                throw IncompleteResult();
            }
            if (check.ProductGroup != product.MarkingGroupId)
            {
                throw new BasketException(BasketError.CatalogChanged);
            }

            var code = new BasketMarkingCode(scan, check.ProductGroup, check.RequestId, check.RequestTimestampMilliseconds);
            return new RegisterMarkingScan(basket.AddMarkingCode(product.Id, epoch, code), "");
        }
        finally
        {
            basket.MarkingScanGate.Release();
        }
    }

    private static RpcException IncompleteResult() =>
        new(new Status(StatusCode.Unavailable, "Incomplete marking verification result."));
}

using Grpc.Core;
using Retail.Inventory.V1;

namespace Retail.Register;

public sealed partial class RegisterSession
{
    public Task<CashReceipt> SaveEgaisCashSaleAsync(StockCache cache, SaleBasket basket, string warehouse, long received,
        IEgaisFiscalDevice device, string connection, CancellationToken token, long bonus = 0)
    {
        RequireEgaisBasket(basket);
        if (_registerId == Guid.Empty || string.IsNullOrWhiteSpace(connection))
        {
            throw new CashPaymentException(CashPaymentError.InvalidContext);
        }
        return cache.SaveEgaisCashSaleAsync(this, basket, warehouse, received, device, connection, token, bonus);
    }

    public Task<CashReceipt?> RecoverEgaisCashSaleAsync(StockCache cache, CancellationToken token) =>
        IsOffline || _registerId == Guid.Empty ? Task.FromResult<CashReceipt?>(null) : cache.RecoverEgaisCashSaleAsync(this, null, token);

    internal async Task<EgaisSaleCheque?> AuthorizeEgaisCashSaleAsync(CashReceipt receipt, string connection, CancellationToken token)
    {
        if (IsOffline)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "EGAIS checkout requires a server connection."));
        }
        if (receipt.RegisterId != _registerId || receipt.CashierId != User.Id || receipt.Origin != Origin)
        {
            throw new CashPaymentException(CashPaymentError.InvalidContext);
        }
        var sale = receipt.ToSaleRequest();
        var proof = sale.EgaisConfirmation;
        var query = new GetEgaisSaleChequeRequest
        {
            ReceiptId = sale.ReceiptId, RegisterId = sale.RegisterId, CacheEpoch = sale.CacheEpoch, ReservationId = proof.ReservationId
        };
        if (await FindEgaisSaleChequeAsync(query, token).ConfigureAwait(false) is { } known)
        {
            return known;
        }
        try
        {
            var reservation = await _stock.ReserveEgaisSaleAsync(new ReserveEgaisSaleRequest
            {
                ReceiptId = sale.ReceiptId, RegisterId = sale.RegisterId, WarehouseId = sale.WarehouseId,
                CacheEpoch = sale.CacheEpoch, ReservationId = proof.ReservationId, Lines = { sale.Lines }, Marks = { proof.Marks }
            }, Headers, cancellationToken: token).ResponseAsync.ConfigureAwait(false);
            if (reservation.ExpiresAtUnixSeconds == 0)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "The receipt marks could not be reserved."));
            }
            return await _stock.SubmitEgaisSaleChequeAsync(new SubmitEgaisSaleChequeRequest
            {
                ReceiptId = sale.ReceiptId, RegisterId = sale.RegisterId, CacheEpoch = sale.CacheEpoch, ReservationId = proof.ReservationId,
                Connection = connection, Pricing = sale.Pricing, FiscalRegisterNumber = proof.FiscalRegisterNumber,
                FiscalShiftNumber = proof.FiscalShiftNumber, FiscalDocumentNumber = proof.FiscalDocumentNumber,
                BonusPayment = receipt.BonusPaymentKopecks == 0 ? null : sale
            }, Headers, cancellationToken: token).ResponseAsync.ConfigureAwait(false);
        }
        catch (RpcException problem) when (problem.StatusCode is StatusCode.InvalidArgument or StatusCode.FailedPrecondition
            or StatusCode.AlreadyExists or StatusCode.NotFound
            || receipt.BonusPaymentKopecks > 0 && problem.StatusCode == StatusCode.ResourceExhausted)
        {
            if (await FindEgaisSaleChequeAsync(query, token).ConfigureAwait(false) is { } actual)
            {
                return actual;
            }
            await _stock.ReleaseEgaisSaleAsync(new ReleaseEgaisSaleRequest
            {
                ReceiptId = sale.ReceiptId, RegisterId = sale.RegisterId, CacheEpoch = sale.CacheEpoch, ReservationId = proof.ReservationId
            }, Headers, cancellationToken: token).ResponseAsync.ConfigureAwait(false);
            throw new CashPaymentException(problem.StatusCode == StatusCode.ResourceExhausted
                ? CashPaymentError.InsufficientBonusBalance : CashPaymentError.EgaisRejected);
        }
    }

    private async Task<EgaisSaleCheque?> FindEgaisSaleChequeAsync(GetEgaisSaleChequeRequest request, CancellationToken token)
    {
        try
        {
            return await _stock.GetEgaisSaleChequeAsync(request, Headers, cancellationToken: token).ResponseAsync.ConfigureAwait(false);
        }
        catch (RpcException problem) when (problem.StatusCode == StatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<EgaisMarkCheck> ScanEgaisMarkAsync(SaleBasket basket, string code, CancellationToken token)
    {
        var warehouse = RequireEgaisBasket(basket);
        var request = new CheckEgaisMarksRequest { WarehouseId = warehouse, Marks = { new EgaisMarkScan { Code = code } } };
        var reply = await _stock.CheckEgaisMarksAsync(request, Headers, cancellationToken: token).ResponseAsync.ConfigureAwait(false);
        var mark = reply.Marks.Single();
        if (mark.Status == EgaisMarkStatus.Available)
        {
            basket.AddEgaisMark(mark.ProductId, mark.Code);
        }
        return mark;
    }

    public Task<ReserveEgaisSaleReply> ReserveEgaisSaleAsync(SaleBasket basket, Guid reservationId, CancellationToken token)
    {
        var warehouse = RequireEgaisBasket(basket);
        var request = new ReserveEgaisSaleRequest
        {
            ReceiptId = basket.ReceiptId.ToString(), RegisterId = _registerId.ToString(),
            WarehouseId = warehouse, CacheEpoch = basket.CatalogEpoch, ReservationId = reservationId.ToString()
        };
        request.Lines.AddRange(basket.Lines.Select(line => new SaleLine { ProductId = line.Product.Id, QuantityMilli = line.QuantityMilli }));
        request.Marks.AddRange(basket.Lines.SelectMany(line => (line.EgaisMarks ?? [])
            .Select(code => new EgaisMarkScan { Code = code, ProductId = line.Product.Id })));
        return _stock.ReserveEgaisSaleAsync(request, Headers, cancellationToken: token).ResponseAsync;
    }

    public Task ReleaseEgaisSaleAsync(SaleBasket basket, Guid reservationId, CancellationToken token)
    {
        RequireEgaisBasket(basket);
        return _stock.ReleaseEgaisSaleAsync(new ReleaseEgaisSaleRequest
        {
            ReceiptId = basket.ReceiptId.ToString(), RegisterId = _registerId.ToString(),
            CacheEpoch = basket.CatalogEpoch, ReservationId = reservationId.ToString()
        }, Headers, cancellationToken: token).ResponseAsync;
    }

    private string RequireEgaisBasket(SaleBasket basket)
    {
        if (IsOffline)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "EGAIS mark verification requires a server connection."));
        }
        if (!string.Equals(basket.Origin, Origin, StringComparison.Ordinal) || basket.WarehouseId is not { } warehouse)
        {
            throw new BasketException(BasketError.InvalidHeldBasket);
        }
        return warehouse;
    }
}

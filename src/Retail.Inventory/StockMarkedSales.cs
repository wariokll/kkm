using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Retail.Inventory.V1;
using Retail.Marking;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed partial class StockService
{
    [Authorize(Roles = "admin,cashier")]
    public override Task<PrepareMarkedSaleReply> PrepareMarkedSale(PrepareMarkedSaleRequest request, ServerCallContext context)
    {
        var sale = request.Sale ?? throw Invalid("Provide the marked sale.");
        RequireMarkedCashSale(sale);
        if (sale.MarkingConfirmation is not null || request.Marks.Count is < 1 or > 100
            || request.CalculateSize() > 32 * 1024)
        {
            throw Invalid("Provide between 1 and 100 distinct marks and a sale awaiting fiscalization.");
        }

        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mark in request.Marks)
        {
            RequiredId(mark.ProductId, "marks.product_id");
            if (!MarkingDataMatrix.TryGetGtin(mark.DataMatrix, out _) || !identities.Add(MarkingDataMatrix.Identity(mark.DataMatrix)))
            {
                throw Invalid("A Data Matrix code is invalid or repeated.");
            }
        }

        var epoch = RegisterEpoch(sale.CacheEpoch) ?? throw Invalid("Provide the register database epoch.");
        RequiredId(request.FiscalDeviceId, "fiscal_device_id");
        RequiredId(request.FiscalShiftId, "fiscal_shift_id");
        return inventory.PrepareMarkedSaleAsync(Actor(context), RequiredId(sale.ReceiptId, "receipt_id"),
            CheckSessionRegisterId(context, sale.RegisterId, requireBound: true), RequiredId(sale.WarehouseId, "warehouse_id"),
            epoch, RegisterSaleLines(sale), request, markingCheck, context.CancellationToken);
    }

    [Authorize(Roles = "admin,cashier")]
    public override Task<CancelMarkedSaleReply> CancelMarkedSale(CancelMarkedSaleRequest request, ServerCallContext context)
    {
        var epoch = RegisterEpoch(request.CacheEpoch) ?? throw Invalid("Provide the register database epoch.");
        RequiredId(request.FiscalDeviceId, "fiscal_device_id");
        RequiredId(request.FiscalShiftId, "fiscal_shift_id");
        OptionalId(request.AuthorizationId, "authorization_id");
        return inventory.CancelMarkedSaleAsync(Actor(context), RequiredId(request.ReceiptId, "receipt_id"),
            CheckSessionRegisterId(context, request.RegisterId, requireBound: true), epoch, request, context.CancellationToken);
    }

    private static void RequireMarkedCashSale(SubmitRegisterSaleRequest request)
    {
        if (request.Pricing is null || request.EgaisConfirmation is not null || request.CardPayment is not null
            || request.BonusCard is not null || request.CustomerId.Length != 0)
        {
            throw Invalid("A marked sale requires priced cash lines.");
        }
    }

    private static void ValidateMarkedReturn(SubmitRegisterReturnRequest request, bool approval)
    {
        if (request.MarkingCodes.Count == 0 && request.MarkingFiscal is null)
        {
            return;
        }
        if (request.MarkingCodes.Count is < 1 or > 100 || request.CalculateSize() > 32 * 1024
            || request.CardRefund is not null || request.EgaisConfirmation is not null || request.HasBonusPaymentKopecks
            || (approval ? request.MarkingFiscal is not null : request.MarkingFiscal is null))
        {
            throw Invalid("Provide the original codes for a marked cash return and fiscal confirmation at posting.");
        }
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mark in request.MarkingCodes)
        {
            RequiredId(mark.ProductId, "marking_codes.product_id");
            if (!MarkingDataMatrix.TryGetGtin(mark.DataMatrix, out _) || !identities.Add(MarkingDataMatrix.Identity(mark.DataMatrix)))
            {
                throw Invalid("A returned Data Matrix code is invalid or repeated.");
            }
        }
        if (request.MarkingFiscal is { } fiscal)
        {
            RequiredId(fiscal.FiscalDeviceId, "marking_fiscal.fiscal_device_id");
            RequiredId(fiscal.FiscalShiftId, "marking_fiscal.fiscal_shift_id");
            if (fiscal.FiscalDocumentNumber <= 0)
            {
                throw Invalid("Provide the marked return fiscal document number.");
            }
        }
    }
}

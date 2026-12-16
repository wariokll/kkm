using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Retail.Reception.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

[Authorize(Roles = "admin,stock_clerk,accountant")]
internal sealed class ReceptionService(PostgresInventory inventory, IConfiguration configuration)
    : ReceptionDesk.ReceptionDeskBase
{
    public override Task<ListReceiptsReply> ListReceipts(ListReceiptsRequest request, ServerCallContext context)
    {
        if (request.AfterPosition > long.MaxValue || request.PageSize is < 0 or > 200)
        {
            throw Invalid("Invalid receipt cursor or page size.");
        }

        return inventory.ListReceptionAsync((long)request.AfterPosition, request.PageSize == 0 ? 50 : request.PageSize,
            context.CancellationToken);
    }

    public override Task<ReceptionRecord> GetReceipt(GetReceiptRequest request, ServerCallContext context) =>
        inventory.GetReceptionAsync(RequiredId(request.Id, "id"), context.CancellationToken);

    [Authorize(Roles = "admin,stock_clerk")]
    public override Task<ReceptionRecord> SubmitInvoice(SubmitInvoiceRequest request, ServerCallContext context)
    {
        request.Id = RequiredId(request.Id, "id").ToString();
        request.SupplierId = RequiredId(request.SupplierId, "supplier_id").ToString();
        request.WarehouseId = RequiredId(request.WarehouseId, "warehouse_id").ToString();
        request.SupplierReference = Text(request.SupplierReference.Trim(), "supplier_reference", 160);
        request.SupplierDocumentNumber = Text(request.SupplierDocumentNumber.Trim(), "supplier_document_number", 100);
        if (request.Simulation && !configuration.GetValue("Reception:EnableSimulation", false))
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Reception simulation is not enabled."));
        }
        if (request.Lines.Count is < 1 or > 100)
        {
            throw Invalid("An invoice must have between 1 and 100 lines.");
        }
        foreach (var line in request.Lines)
        {
            line.SupplierSku = Text(line.SupplierSku.Trim(), "supplier_sku", 160);
            if (line.QuantityMilli is <= 0 or > 1_000_000_000_000
                || line.UnitCostKopecks is < 0 or > 1_000_000_000_000)
            {
                throw Invalid("Invalid quantity or unit cost.");
            }
            if (line.ExpirationDate.Length != 0)
            {
                _ = Date(line.ExpirationDate, "expiration_date");
            }
            if (line.RegulatorySystems.Any(system => system is not
                (RegulatorySystem.Egais or RegulatorySystem.Marking or RegulatorySystem.Mercury))
                || line.RegulatorySystems.Distinct().Count() != line.RegulatorySystems.Count)
            {
                throw Invalid("Invalid regulatory system list.");
            }
        }

        return inventory.SubmitReceptionAsync(Actor(context), request, context.CancellationToken);
    }

    [Authorize(Roles = "admin,stock_clerk")]
    public override Task<MapSupplierProductRequest> MapSupplierProduct(MapSupplierProductRequest request, ServerCallContext context) =>
        inventory.MapReceptionProductAsync(Actor(context),
            RequiredId(request.SupplierId, "supplier_id"), Text(request.SupplierSku.Trim(), "supplier_sku", 160),
            RequiredId(request.ProductId, "product_id"), context.CancellationToken);

    [Authorize(Roles = "admin,stock_clerk")]
    public override Task<ReceptionRecord> PostInvoice(PostInvoiceRequest request, ServerCallContext context) =>
        inventory.PostReceptionAsync(Actor(context), RequiredId(request.Id, "id"), context.CancellationToken);
}

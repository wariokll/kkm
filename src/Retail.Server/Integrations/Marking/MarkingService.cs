using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Npgsql;
using Retail.Inventory;
using Retail.Marking;
using Retail.Marking.V1;
using MarkingApi = Retail.Marking.V1.Marking;

namespace Retail.Server.Integrations.Marking;

internal sealed partial class MarkingService(PiotCodeCheck codeCheck, IInventoryMarkingCatalog catalog,
    IInventoryMarkingWriteOffs writeOffs, NpgsqlDataSource dataSource, IntegrationStore exchange, GisMtWriteOffAdapter gisMt,
    IIntegrationSecrets secrets, GisMtIncomingReceipts incomingReceipts, IInventoryMarkingReceipts inventoryReceipts)
    : MarkingApi.MarkingBase
{
    [Authorize(Roles = "admin,cashier")]
    public override async Task<CheckMarkingCodesReply> CheckCodes(CheckMarkingCodesRequest request, ServerCallContext context)
    {
        if (request.Codes.Count is < 1 or > 32)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Pass 1 to 32 marking codes."));
        }

        var productIds = new Guid[request.Codes.Count];
        var gtins = new string[request.Codes.Count];
        var identities = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < productIds.Length; index++)
        {
            var scan = request.Codes[index];
            if (!Guid.TryParseExact(scan.ProductId, "D", out productIds[index]) || productIds[index] == Guid.Empty
                || !MarkingDataMatrix.TryGetGtin(scan.DataMatrix, out gtins[index])
                || !identities.Add(MarkingDataMatrix.Identity(scan.DataMatrix)))
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument,
                    "Each code must be a distinct GS1 Data Matrix scan with a product ID."));
            }
        }

        var token = context.CancellationToken;
        var products = await catalog.ReadMarkingProductsAsync(productIds, token);
        var scans = new PiotScan[productIds.Length];
        for (var index = 0; index < productIds.Length; index++)
        {
            if (!products.TryGetValue(productIds[index], out var product))
            {
                throw new RpcException(new Status(StatusCode.NotFound, "The product does not exist."));
            }

            if (product.GroupId == 0)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "The product has no marking group."));
            }

            var scan = request.Codes[index].DataMatrix;
            if (!product.Barcodes.Any(barcode => MarkingDataMatrix.MatchesGtin(barcode, gtins[index])))
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "The marking GTIN does not match the product."));
            }

            scans[index] = new PiotScan(scan, product.GroupId);
        }

        return await codeCheck.CheckAsync(scans, token);
    }

}

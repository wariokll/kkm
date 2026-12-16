using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Retail.Inventory;
using Retail.Inventory.V1;
using Retail.Marking;
using Retail.Marking.V1;
using static Retail.Server.Integrations.IntegrationService;
using static Retail.Server.Integrations.IntegrationStore;

namespace Retail.Server.Integrations.Marking;

internal sealed partial class MarkingService
{
    [Authorize(Roles = "admin,stock_clerk")]
    public override Task<MarkingIncomingReceipt> ReadIncomingReceipt(ReadMarkingReceiptRequest request, ServerCallContext context) =>
        incomingReceipts.ReadAsync(request, context.CancellationToken);

    [Authorize(Roles = "admin,stock_clerk")]
    public override async Task<PostMarkingReceiptReply> PostIncomingReceipt(PostMarkingReceiptRequest request, ServerCallContext context)
    {
        var source = request.Source ?? throw Failure(StatusCode.InvalidArgument, "Specify the source UTD.");
        GisMtIncomingReceipts.ValidateSource(source);
        var id = RequiredId(request.DocumentId);
        var warehouse = RequiredId(request.WarehouseId);
        var supplier = RequiredId(request.SupplierId);
        if (request.Lots.Count == 0 || request.Lots.Count > GisMtIncomingReceipts.MaximumPackages)
        {
            throw Failure(StatusCode.InvalidArgument, "Provide one or more scanned lots.");
        }

        var canonical = new PostMarkingReceiptRequest
        {
            DocumentId = id.ToString(), WarehouseId = warehouse.ToString(), SupplierId = supplier.ToString(),
            Source = new ReadMarkingReceiptRequest { ExternalDocumentId = source.ExternalDocumentId, ProductGroup = source.ProductGroup }
        };
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        var lots = new List<MarkingReceiptLotInput>();
        var scans = new List<ReceiptScan>();
        var normalized = request.Lots.Select(lot =>
        {
            var copy = new MarkingReceiptLot
            {
                LineNumber = lot.LineNumber, ProductId = RequiredId(lot.ProductId).ToString(),
                UnitCostKopecks = lot.UnitCostKopecks, ExpirationDate = lot.ExpirationDate,
                ProductionBatchNumber = lot.ProductionBatchNumber.TrimEnd('\r', '\n')
            };
            copy.DataMatrices.AddRange(lot.DataMatrices.Select(NormalizeScan).Order(StringComparer.Ordinal));
            return copy;
        }).OrderBy(lot => lot.LineNumber).ThenBy(lot => lot.DataMatrices.FirstOrDefault(), StringComparer.Ordinal);
        foreach (var lot in normalized)
        {
            if (lot.LineNumber <= 0 || lot.DataMatrices.Count == 0
                || lot.DataMatrices.Count > GisMtIncomingReceipts.MaximumPackages - claimed.Count
                || lot.UnitCostKopecks is < 0 or > 1_000_000_000_000)
            {
                throw Failure(StatusCode.InvalidArgument, "Specify a line, cost and scanned packages for each lot.");
            }
            if (lot.ExpirationDate.Length != 0)
            {
                RequiredDate(lot.ExpirationDate);
            }
            var codes = new List<string>();
            foreach (var scan in lot.DataMatrices)
            {
                var identity = MarkingDataMatrix.Identity(scan);
                if (!MarkingDataMatrix.TryGetGtin(scan, out var gtin) || !claimed.Add(identity))
                {
                    throw Failure(StatusCode.InvalidArgument, "Provide distinct GS1 Data Matrix scans for the received packages.");
                }
                if (lot.ProductionBatchNumber.Length != 0 && (source.ProductGroup != 8
                    || !GisMtIncomingReceipts.IsProductionBatch(lot.ProductionBatchNumber, gtin)))
                {
                    throw Failure(StatusCode.InvalidArgument, "The production batch number must match the GTIN of every scanned package in the lot.");
                }
                codes.Add(identity);
                scans.Add(new ReceiptScan(lot.LineNumber, gtin, identity, lot.ProductionBatchNumber));
            }
            lots.Add(new MarkingReceiptLotInput(new ReceiptLine
            {
                ProductId = lot.ProductId, QuantityMilli = codes.Count * 1000L, UnitCostKopecks = lot.UnitCostKopecks,
                ExpirationDate = lot.ExpirationDate
            }, lot.LineNumber, codes, lot.ProductionBatchNumber));
            canonical.Lots.Add(lot);
        }

        var receipt = new MarkingReceiptInput(id, warehouse, supplier, source.ExternalDocumentId, source.ProductGroup, canonical.ToByteArray());
        var token = context.CancellationToken;
        var replay = await inventoryReceipts.ReadReplayAsync(receipt, token);
        if (replay is not null)
        {
            return Reply(replay);
        }
        var confirmed = await incomingReceipts.ReadAsync(canonical.Source, token);
        var selected = scans.ToLookup(scan => (scan.Line, scan.Gtin), scan => scan.Identity);
        if (selected.Count != confirmed.Positions.Count || confirmed.Positions.Any(position =>
        {
            var actual = selected[(position.LineNumber, position.Gtin)].ToHashSet(StringComparer.Ordinal);
            return actual.Count != position.Identities.Count + position.UnlistedPackages || !actual.IsSupersetOf(position.Identities);
        }))
        {
            throw Failure(StatusCode.FailedPrecondition, "The scanned packages must match the accepted UTD lines and quantities.");
        }
        CheckReceiptBatches(confirmed, scans);
        return Reply(await inventoryReceipts.PostAsync(Actor(context), receipt, confirmed.SupplierInn, lots, token));
    }

    private static void CheckReceiptBatches(MarkingIncomingReceipt receipt, List<ReceiptScan> scans)
    {
        if (receipt.Batches.Count == 0 && scans.All(scan => scan.ProductionBatchNumber.Length == 0))
        {
            return;
        }
        var listed = receipt.Positions.SelectMany(position => position.Identities).ToHashSet(StringComparer.Ordinal);
        if (scans.Any(scan => scan.ProductionBatchNumber.Length != 0 && listed.Contains(scan.Identity)))
        {
            throw Failure(StatusCode.FailedPrecondition, "Use a separate lot for packages individually listed in the UTD.");
        }
        var actual = scans.Where(scan => !listed.Contains(scan.Identity)).ToLookup(scan => (scan.Gtin, scan.ProductionBatchNumber));
        if (actual.Count != receipt.Batches.Count || receipt.Batches.Any(batch =>
            actual[(batch.Gtin, batch.ProductionBatchNumber)].Count() != batch.Packages))
        {
            throw Failure(StatusCode.FailedPrecondition, "The counted packages must match each production batch confirmed by GIS MT.");
        }
    }

    private sealed record ReceiptScan(int Line, string Gtin, string Identity, string ProductionBatchNumber);

    private static PostMarkingReceiptReply Reply(DocumentReply reply) =>
        new() { DocumentId = reply.DocumentId, Duplicate = reply.Duplicate };

    private static string NormalizeScan(string input)
    {
        var scan = input.TrimEnd('\r', '\n');
        return scan.StartsWith("]d2", StringComparison.Ordinal) ? scan[3..] : scan;
    }
}

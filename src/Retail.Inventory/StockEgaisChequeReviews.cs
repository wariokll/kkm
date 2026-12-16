using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed partial class StockService
{
    [Authorize(Roles = "admin")]
    public override Task<ListPendingEgaisChequeReviewsReply> ListPendingEgaisChequeReviews(ListPendingEgaisChequeReviewsRequest request,
        ServerCallContext context)
    {
        if (request.Offset is < 0 or > 1_000_000 || request.PageSize is < 0 or > 100)
        {
            throw Invalid("Provide valid EGAIS review pagination.");
        }
        return inventory.ListPendingEgaisChequeReviewsAsync(request.Offset, request.PageSize == 0 ? 25 : request.PageSize,
            context.CancellationToken);
    }

    [Authorize(Roles = "admin")]
    public override Task<EgaisChequeReview> GetEgaisChequeReview(EgaisChequeReviewKey request, ServerCallContext context)
    {
        var (kind, operation) = ReviewKey(request);
        return inventory.GetEgaisChequeReviewAsync(kind, operation, context.CancellationToken);
    }

    [Authorize(Roles = "admin")]
    public override Task<EgaisChequeReview> ReconcileEgaisCheque(ReconcileEgaisChequeRequest request, ServerCallContext context)
    {
        var (kind, operation) = ReviewKey(request.Key);
        var note = Text(request.EvidenceNote, "evidence_note", 1000).Trim();
        if (request.DocumentXml.Length is 0 or > 48 * 1024 || request.ReplyXml.Length is 0 or > 8 * 1024)
        {
            throw Invalid("Provide the original XML request and its retained UTM response.");
        }
        var result = egaisTransport.ReadRetainedReply(request.ReplyXml.ToByteArray());
        if (result.Status is not (EgaisSaleChequeStatus.Signed or EgaisSaleChequeStatus.Rejected))
        {
            throw Invalid("The retained UTM response must contain a signature and verification URL or a definite rejection.");
        }
        return inventory.ReconcileEgaisChequeAsync(Actor(context), kind, operation, request, result, note, context.CancellationToken);
    }

    private static (EgaisChequeReviewKind Kind, Guid Operation) ReviewKey(EgaisChequeReviewKey? key)
    {
        if (key?.Kind is not (EgaisChequeReviewKind.Sale or EgaisChequeReviewKind.Cancellation or EgaisChequeReviewKind.Return))
        {
            throw Invalid("Select an EGAIS sale, virtual cancellation or fiscal return.");
        }
        return (key.Kind, RequiredId(key.OperationId, "operation_id"));
    }
}

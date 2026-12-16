using System.Globalization;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Retail.Audit;
using Retail.Audit.V1;

namespace Retail.Server;

[Authorize(Roles = "admin")]
internal sealed class AuditService(PostgresAuditJournal journal) : AuditJournal.AuditJournalBase
{
    public override async Task<ListEntriesReply> ListEntries(ListEntriesRequest request, ServerCallContext context)
    {
        if (request.AfterPosition < 0 || request.PageSize is < 0 or > 200)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid audit cursor or page size."));
        }

        var limit = request.PageSize == 0 ? 100 : request.PageSize;
        var entries = await journal.ListAsync(request.AfterPosition, limit + 1, context.CancellationToken);
        var reply = new ListEntriesReply { HasMore = entries.Count > limit };
        reply.Entries.AddRange(entries.Take(limit).Select(entry => new AuditEntry
        {
            Position = entry.Position,
            OccurredAtUtc = entry.OccurredAt.ToString("O", CultureInfo.InvariantCulture),
            ActorId = entry.ActorId?.ToString() ?? "",
            Action = entry.Action,
            SubjectId = entry.SubjectId.ToString(),
            PreviousHash = ByteString.CopyFrom(entry.PreviousHash),
            Hash = ByteString.CopyFrom(entry.Hash)
        }));
        return reply;
    }

    public override async Task<VerifyChainReply> VerifyChain(VerifyChainRequest request, ServerCallContext context)
    {
        var result = await journal.VerifyAsync(context.CancellationToken);
        return new VerifyChainReply
        {
            Valid = result.Valid, CheckedEntries = result.CheckedEntries, FirstInvalidPosition = result.FirstInvalidPosition
        };
    }
}

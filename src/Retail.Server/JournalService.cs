using System.Security.Claims;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Retail.Inventory;
using Retail.Prototype.V1;

namespace Retail.Server;

[Authorize(Roles = "admin,cashier")]
internal sealed class JournalService(PostgresEventStore events) : EventJournal.EventJournalBase
{
    public override async Task<AppendEventReply> Append(AppendEventRequest request, ServerCallContext context)
    {
        if (!Guid.TryParseExact(request.EventId, "D", out var id) || id.Version != 7)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "event_id must be a UUIDv7."));
        }

        if (string.IsNullOrWhiteSpace(request.EventType) || request.EventType.Length > 80
            || request.EventType.Contains('\0') || request.Payload.Length > 32 * 1024)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid event type or payload size."));
        }

        if (request.EventType is PostgresEventStore.RegisterSaleType or PostgresEventStore.RegisterReturnType)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Use the typed Stock API for register receipts."));
        }

        var actor = Guid.Parse(context.GetHttpContext().User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var result = await events.AppendAsync(actor, id, request.EventType, request.Payload.ToByteArray(),
            context.CancellationToken);
        if (result is null)
        {
            throw new RpcException(new Status(StatusCode.AlreadyExists, "The event ID has different content."));
        }

        return new AppendEventReply { Sequence = result.Sequence, Duplicate = result.Duplicate };
    }
}


using System.Globalization;
using System.Security.Claims;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Retail.Integrations.V1;
using Retail.Server.Integrations.Egais;
using Retail.Server.Integrations.Marking;
using static Retail.Server.Integrations.IntegrationStore;

namespace Retail.Server.Integrations;

[Authorize(Roles = "admin")]
internal sealed partial class IntegrationService(IntegrationStore store, IEnumerable<IIntegrationAdapter> adapters, UtmConnections utm)
    : IntegrationExchange.IntegrationExchangeBase
{
    public override Task<IntegrationRule> PublishRule(IntegrationRule request, ServerCallContext context)
    {
        var id = RequiredId(request.Id);
        var date = RequiredDate(request.EffectiveFrom);
        RequireOperation(request.Adapter, request.Operation);
        if (request.Configuration.Length > 8192 || request.SecretReference.Length != 0 && !IsCode(request.SecretReference))
        {
            throw Failure(StatusCode.InvalidArgument, "Invalid rule configuration or secret reference.");
        }

        var normalized = request.Clone();
        normalized.Id = id.ToString();
        return store.PublishAsync(id, Actor(context), date, normalized, context.CancellationToken);
    }

    public override async Task<IntegrationRule> ResolveRule(ResolveIntegrationRuleRequest request, ServerCallContext context)
    {
        RequireCodes(request.Adapter, request.Operation);
        return await store.ResolveAsync(request.Adapter, request.Operation, RequiredDate(request.BusinessDate), context.CancellationToken)
            ?? throw Failure(StatusCode.NotFound, "No integration rule is effective for the business date.");
    }

    public override Task<EnqueueIntegrationReply> Enqueue(EnqueueIntegrationRequest request, ServerCallContext context)
    {
        var id = RequiredId(request.Id);
        var date = RequiredDate(request.BusinessDate);
        RequireCodes(request.Adapter, request.Operation);
        if (request.Adapter == GisMtWriteOffAdapter.AdapterName && request.Operation == GisMtWriteOffAdapter.Operation)
        {
            throw Failure(StatusCode.FailedPrecondition, "Use Marking.SubmitWriteOff to reserve the affected stock.");
        }
        if (request.Payload.Length > 32_768)
        {
            throw Failure(StatusCode.InvalidArgument, "The integration request is larger than 32 KiB.");
        }

        return store.EnqueueAsync(id, Actor(context), date, request, Supports(request.Adapter, request.Operation),
            context.CancellationToken);
    }

    public override async Task<IntegrationOperation> GetOperation(GetIntegrationOperationRequest request, ServerCallContext context) =>
        await store.GetOperationAsync(RequiredId(request.Id), context.CancellationToken)
            ?? throw Failure(StatusCode.NotFound, "The integration operation does not exist.");

    public override async Task<ListIntegrationHistoryReply> ListHistory(ListIntegrationHistoryRequest request, ServerCallContext context)
    {
        if (request.AfterPosition < 0 || request.PageSize is < 0 or > 200)
        {
            throw Failure(StatusCode.InvalidArgument, "Invalid exchange journal cursor or page size.");
        }

        var id = RequiredId(request.Id);
        var result = await store.ListHistoryAsync(id, request.AfterPosition, request.PageSize == 0 ? 100 : request.PageSize,
            context.CancellationToken);
        if (result.Entries.Count == 0 && await store.GetOperationAsync(id, context.CancellationToken) is null)
        {
            throw Failure(StatusCode.NotFound, "The integration operation does not exist.");
        }
        return result;
    }

    private void RequireOperation(string adapter, string operation)
    {
        RequireCodes(adapter, operation);
        if (!Supports(adapter, operation) && !(adapter == UtmInboxAdapter.AdapterName && operation == UtmSaleTransport.Operation
            && utm.HasConnections))
        {
            throw Failure(StatusCode.FailedPrecondition, "The requested operation is unavailable on this server.");
        }
    }

    private bool Supports(string adapter, string operation) =>
        adapters.Any(candidate => candidate.Name == adapter && candidate.Supports(operation));

    private static void RequireCodes(string adapter, string operation)
    {
        if (!IsCode(adapter) || !IsCode(operation))
        {
            throw Failure(StatusCode.InvalidArgument, "Invalid adapter or operation code.");
        }
    }

    internal static bool IsCode(string value) => value.Length is > 0 and <= 80
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');

    internal static Guid RequiredId(string value) =>
        Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty ? id
            : throw Failure(StatusCode.InvalidArgument, "Provide a non-empty operation or rule UUID.");

    internal static DateOnly RequiredDate(string value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date
            : throw Failure(StatusCode.InvalidArgument, "Provide a date in yyyy-MM-dd format.");

    internal static Guid Actor(ServerCallContext context) =>
        Guid.Parse(context.GetHttpContext().User.FindFirstValue(ClaimTypes.NameIdentifier)!);
}

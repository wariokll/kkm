using System.Security.Claims;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Retail.Egais.V1;
using Retail.Integrations.V1;
using static Retail.Server.Integrations.IntegrationStore;

namespace Retail.Server.Integrations.Egais;

[Authorize(Roles = "admin,stock_clerk")]
internal sealed class EgaisInboxService(UtmConnections connections, IntegrationStore exchange, EgaisInboxStore inbox)
    : EgaisInbox.EgaisInboxBase
{
    public override async Task<RefreshEgaisInboxReply> Refresh(RefreshEgaisInboxRequest request, ServerCallContext context)
    {
        var id = IntegrationService.RequiredId(request.Id);
        var date = IntegrationService.RequiredDate(request.BusinessDate);
        var source = Connection(request.Connection);
        if (request.Offset is < 0 or > 1_000_000 || request.PageSize is < 0 or > 20)
        {
            throw Failure(StatusCode.InvalidArgument, "Invalid UTM offset or page size.");
        }
        var command = new UtmRefreshCommand
        {
            Connection = source.Name, ParticipantId = source.ParticipantId, Offset = request.Offset,
            PageSize = request.PageSize == 0 ? 10 : request.PageSize
        };
        var queued = await exchange.EnqueueAsync(id, IntegrationService.Actor(context), date, new EnqueueIntegrationRequest
        {
            Adapter = UtmInboxAdapter.AdapterName, Operation = UtmInboxAdapter.ReceiveOperation,
            BusinessDate = request.BusinessDate, Payload = command.ToByteString()
        }, operationAvailable: true, context.CancellationToken);
        return new RefreshEgaisInboxReply { Duplicate = queued.Duplicate, Refresh = Describe(queued.Operation) };
    }

    public override async Task<EgaisRefresh> GetRefresh(GetEgaisRefreshRequest request, ServerCallContext context)
    {
        var operation = await exchange.GetOperationAsync(IntegrationService.RequiredId(request.Id), context.CancellationToken);
        if (operation is not { Adapter: UtmInboxAdapter.AdapterName, Operation: UtmInboxAdapter.ReceiveOperation })
        {
            throw Failure(StatusCode.NotFound, "The inbox refresh does not exist.");
        }
        var caller = context.GetHttpContext().User;
        if (!caller.IsInRole("admin") && caller.FindFirstValue(ClaimTypes.NameIdentifier) != operation.RequestedBy)
        {
            throw Failure(StatusCode.PermissionDenied, "The inbox refresh belongs to another employee.");
        }
        return Describe(operation);
    }

    public override Task<ListEgaisWaybillsReply> ListWaybills(ListEgaisWaybillsRequest request, ServerCallContext context)
    {
        if (request.AfterPosition < 0 || request.PageSize is < 0 or > 50)
        {
            throw Failure(StatusCode.InvalidArgument, "Invalid waybill cursor or page size.");
        }
        return inbox.ListAsync(Connection(request.Connection), request.AfterPosition, request.PageSize == 0 ? 25 : request.PageSize,
            context.CancellationToken);
    }

    public override async Task<EgaisWaybill> GetWaybill(GetEgaisWaybillRequest request, ServerCallContext context) =>
        await inbox.GetAsync(Connection(request.Connection), IntegrationService.RequiredId(request.Id), context.CancellationToken)
            ?? throw Failure(StatusCode.NotFound, "The waybill does not exist.");

    public override Task<SubmitEgaisActReply> SubmitAct(SubmitEgaisActRequest request, ServerCallContext context)
    {
        var id = IntegrationService.RequiredId(request.Id);
        var waybillId = IntegrationService.RequiredId(request.WaybillId);
        var date = IntegrationService.RequiredDate(request.BusinessDate);
        var source = Connection(request.Connection);
        return inbox.SubmitActAsync(source, id, waybillId, IntegrationService.Actor(context), date,
            UtmWaybillAct.Normalize(request, id, waybillId), context.CancellationToken);
    }

    public override async Task<EgaisAct> GetAct(GetEgaisActRequest request, ServerCallContext context) =>
        await inbox.GetActAsync(Connection(request.Connection), IntegrationService.RequiredId(request.Id), context.CancellationToken)
            ?? throw Failure(StatusCode.NotFound, "The act does not exist.");

    public override Task<PostEgaisReceiptReply> PostReceipt(PostEgaisReceiptRequest request, ServerCallContext context) =>
        inbox.PostReceiptAsync(Connection(request.Connection), IntegrationService.RequiredId(request.ActId),
            IntegrationService.Actor(context), request, context.CancellationToken);

    public override Task<SubmitEgaisWriteOffReply> SubmitWriteOff(SubmitEgaisWriteOffRequest request, ServerCallContext context)
    {
        var id = EgaisInboxStore.StockId(request.Id, "id");
        var source = Connection(request.Connection);
        var warehouse = EgaisInboxStore.StockId(request.WarehouseId, "warehouse_id");
        return inbox.SubmitWriteOffAsync(source, id, warehouse, IntegrationService.Actor(context),
            IntegrationService.RequiredDate(request.BusinessDate), UtmWriteOff.Normalize(request, source, id, warehouse), context.CancellationToken);
    }

    public override async Task<EgaisWriteOff> GetWriteOff(GetEgaisWriteOffRequest request, ServerCallContext context) =>
        await inbox.GetWriteOffAsync(Connection(request.Connection), EgaisInboxStore.StockId(request.Id, "id"), context.CancellationToken)
            ?? throw Failure(StatusCode.NotFound, "The EGAIS write-off does not exist.");

    public override Task<RequestEgaisRegisterBalanceReply> RequestRegisterBalance(RequestEgaisRegisterBalanceRequest request,
        ServerCallContext context)
    {
        return inbox.RequestRegisterAsync(Connection(request.Connection), IntegrationService.RequiredId(request.Id),
            IntegrationService.Actor(context), IntegrationService.RequiredDate(request.BusinessDate), ReadWarehouses(request.WarehouseIds),
            context.CancellationToken);
    }

    public override Task<EgaisRegisterBalance> GetRegisterBalance(GetEgaisRegisterBalanceRequest request, ServerCallContext context)
    {
        if (request.Offset < 0 || request.PageSize is < 0 or > 200)
        {
            throw Failure(StatusCode.InvalidArgument, "Invalid register result offset or page size.");
        }
        return inbox.GetRegisterAsync(Connection(request.Connection), IntegrationService.RequiredId(request.Id),
            IntegrationService.Actor(context), context.GetHttpContext().User.IsInRole("admin"), request.Offset,
            request.PageSize == 0 ? 100 : request.PageSize, context.CancellationToken);
    }

    [Authorize(Roles = "admin")]
    public override Task<EgaisRegisterSchedule> SetRegisterSchedule(SetEgaisRegisterScheduleRequest request, ServerCallContext context)
    {
        if (request.IntervalMinutes < 60)
        {
            throw Failure(StatusCode.InvalidArgument, "A register schedule interval is at least 60 minutes.");
        }
        return inbox.SetScheduleAsync(Connection(request.Connection), IntegrationService.Actor(context), request.Enabled, request.IntervalMinutes,
            ReadWarehouses(request.WarehouseIds), context.CancellationToken);
    }

    public override Task<EgaisRegisterSchedule> GetRegisterSchedule(GetEgaisRegisterScheduleRequest request, ServerCallContext context) =>
        inbox.GetScheduleAsync(Connection(request.Connection), context.CancellationToken);

    private static Guid[] ReadWarehouses(IReadOnlyCollection<string> ids)
    {
        if (ids.Count is < 1 or > 50)
        {
            throw Failure(StatusCode.InvalidArgument, "Select between 1 and 50 warehouses for reconciliation.");
        }
        return ids.Select(id => EgaisInboxStore.StockId(id, "warehouse_ids")).Distinct().Order().ToArray();
    }

    private UtmConnection Connection(string name) =>
        connections.Find(name) ?? throw Failure(StatusCode.NotFound, "The UTM connection does not exist.");

    private static EgaisRefresh Describe(IntegrationOperation operation) => new()
    {
        Id = operation.Id, Status = operation.Status, Attempts = operation.Attempts, ResultCode = operation.ResultCode,
        RequestedBy = operation.RequestedBy,
        Result = operation.Status == ExchangeStatus.Succeeded ? EgaisRefreshResult.Parser.ParseFrom(operation.Result) : null
    };
}

using System.Globalization;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Inventory.V1;
using Retail.Reception.V1;

namespace Retail.BackOffice.Desktop;

internal sealed record OfficeRights(bool Clerk, bool Accountant)
{
    internal static OfficeRights For(IEnumerable<string> roles) =>
        new(roles.Any(r => r is "stock_clerk" or "admin"), roles.Any(r => r is "accountant" or "admin"));
}

internal sealed partial class OfficeClient : IAsyncDisposable
{
    private readonly GrpcChannel channel;
    private readonly Accounts.AccountsClient accounts;
    internal readonly Stock.StockClient StockApi;
    internal readonly Commercial.CommercialClient Pricing;
    internal readonly ReceptionDesk.ReceptionDeskClient Reception;
    private Metadata? token;
    internal Uri Endpoint { get; }
    internal User User { get; private set; } = new();
    internal OfficeRights Rights => OfficeRights.For(User.Roles);
    internal CallOptions Call => new(token, DateTime.UtcNow.AddSeconds(15), operation);
    private CancellationToken operation;
    internal void SetToken(CancellationToken current) => operation = current;

    internal static Uri ValidateEndpoint(string server)
    {
        if (!Uri.TryCreate(server, UriKind.Absolute, out var uri)
            || uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query != "" || uri.Fragment != ""
            || !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback))
            throw new FormatException("Используйте HTTPS. HTTP допустим только для локального сервера.");
        return uri;
    }

    internal OfficeClient(string server, HttpMessageHandler? transport = null)
    {
        Endpoint = ValidateEndpoint(server);
        channel = GrpcChannel.ForAddress(Endpoint, new GrpcChannelOptions
        {
            HttpHandler = transport ?? new SocketsHttpHandler { AllowAutoRedirect = false }, DisposeHttpClient = true
        });
        accounts = new(channel);
        StockApi = new(channel);
        Pricing = new(channel);
        Reception = new(channel);
    }

    internal async Task LoginAsync(string login, string password)
    {
        var session = await accounts.LoginAsync(new LoginRequest { Login = login, Password = password }, Call);
        token = new Metadata { { "authorization", "Bearer " + session.Token } };
        User = session.User;
        if (!Rights.Clerk && !Rights.Accountant)
            throw new FormatException("Нет доступа к АРМ. Нужна роль товароведа или бухгалтера.");
    }

    internal Task CheckSessionAsync() => CheckSessionAsync(Call);

    internal async Task CheckSessionAsync(CallOptions options)
    {
        var current = await accounts.GetCurrentUserAsync(new(), options);
        if (current.Id != User.Id || OfficeRights.For(current.Roles) != Rights || current.Roles.Contains("admin") != CanManageRegisterAccess)
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Role changed"));
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (token != null)
                await accounts.LogoutAsync(new(), token, deadline: DateTime.UtcNow.AddSeconds(2));
        }
        catch (RpcException) { /* The token is not retained locally, even if the server is unreachable. */ }
        finally { token = null; channel.Dispose(); }
    }

    internal async Task<StockItem[]> StockAsync(string warehouse)
    {
        var request = new SyncStockRequest { WarehouseId = warehouse, PageSize = 200 };
        var rows = new Dictionary<string, StockItem>();
        while (true)
        {
            var page = await StockApi.SyncStockAsync(request, Call);
            if (page.ResetRequired || page.HasMore && page.NextRevision <= request.AfterRevision)
                throw new FormatException("Снимок устарел. Повторите загрузку остатков.");
            foreach (var row in page.Items) rows[row.ProductId] = row;
            if (!page.HasMore) return rows.Values.OrderBy(r => r.Name).ToArray();
            request.AfterRevision = page.NextRevision;
            request.CacheEpoch = page.CacheEpoch;
        }
    }

    internal async Task<StockExpiryReply> StockExpiryAsync(string warehouse, string product, DateOnly operationalDate,
        CancellationToken cancellationToken)
    {
        // Unlike a document operation, this read must not disable changing the selection.
        var options = Call.WithCancellationToken(cancellationToken);
        await CheckSessionAsync(options);
        var date = operationalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var reply = await StockApi.GetStockExpiryAsync(new()
        {
            WarehouseId = warehouse, ProductId = product, OperationalDate = date, Scope = StockExpiryScope.AllAccountedLots
        }, options);
        if (reply.Scope != StockExpiryScope.AllAccountedLots || reply.OperationalDate != date
            || reply.DatedNotExpiredQuantityMilli < 0 || reply.ExpiredQuantityMilli < 0
            || reply.UndatedQuantityMilli < 0 || reply.EgaisSourceLineHeldQuantityMilli < 0)
        {
            throw new InvalidDataException("Invalid stock expiry result.");
        }
        return reply;
    }

    internal async Task<ReceptionRecord[]> ReceiptsAsync(string warehouse)
    {
        var request = new ListReceiptsRequest { PageSize = 30 };
        List<ReceptionRecord> rows = [];
        while (true)
        {
            var page = await Reception.ListReceiptsAsync(request, Call);
            rows.AddRange(page.Receipts.Where(r => r.WarehouseId == warehouse));
            if (!page.HasMore) return rows.ToArray();
            if (page.NextPosition <= request.AfterPosition) throw new FormatException("Не удалось обновить журнал приёмки.");
            request.AfterPosition = page.NextPosition;
        }
    }

    internal async Task<Draft> PrepareAsync(DraftInput input)
    {
        if (!Rights.Clerk) throw new FormatException("Только товаровед может проводить документы.");
        if (input.Kind == Operation.Revalue && input.PriceType == "")
            throw new FormatException("Выберите тип цены.");
        if (input.Kind == Operation.WriteOff && string.IsNullOrWhiteSpace(input.Reason))
            throw new FormatException("Укажите причину списания.");
        var draft = new Draft(input);
        foreach (var row in Scan.Read(input.Rows, input.Kind))
        {
            var product = await StockApi.FindProductByBarcodeAsync(new() { Barcode = row.Barcode }, Call);
            var snapshot = input.Kind == Operation.Count
                ? await StockApi.GetInventorySnapshotAsync(new() { WarehouseId = input.Warehouse, ProductId = product.Id }, Call)
                : null;
            var price = input.Kind == Operation.Revalue ? await Pricing.GetProductPriceAsync(new()
            {
                ProductId = product.Id, PriceTypeId = input.PriceType, AsOf = draft.Revalue.EffectiveFrom
            }, Call) : null;
            draft.Add(row, product, snapshot, price);
        }
        return draft;
    }

    internal async Task<DocumentReply> PostAsync(Draft draft)
    {
        if (!Rights.Clerk) throw new FormatException("Только товаровед может проводить документы.");
        return draft.Input.Kind switch
        {
            Operation.Count => await StockApi.PostInventoryCountAsync(draft.Count, Call),
            Operation.Receipt => await StockApi.PostReceiptAsync(draft.Receipt, Call),
            Operation.WriteOff => await StockApi.PostWriteOffAsync(draft.WriteOff, Call),
            Operation.Revalue when draft.RequiresDiscountPreservation => await PostDiscountedAsync(draft),
            Operation.Revalue => await Pricing.PostRevaluationAsync(draft.Revalue, Call),
            _ => throw new FormatException("Выберите операцию.")
        };
    }

    private async Task<DocumentReply> PostDiscountedAsync(Draft draft)
    {
        // The server can change between preview and post. Never retry a discounted document
        // through the legacy method when the serving endpoint lacks the guarantee.
        try { return await Pricing.PostDiscountPreservingRevaluationAsync(draft.Revalue, Call); }
        catch (RpcException error) when (error.StatusCode == StatusCode.Unimplemented)
        {
            throw new FormatException("Этот сервер не поддерживает переоценку с сохранением скидки. Проверьте UUID перед повтором.", error);
        }
    }
}

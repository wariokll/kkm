using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Inventory.V1;

internal static class StockExpiryScenario
{
    internal static async Task RunAsync(Uri address)
    {
        using var limit = ScenarioBudget.Start(45);
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel,address,token);
        var accounts = new Accounts.AccountsClient(admin);
        var stock = new Stock.StockClient(admin);
        var warehouse = Reference("Stock expiry fixture");
        var other = Reference("Stock expiry isolated warehouse");
        var product = Reference("Stock expiry fixture SKU");
        var secondProduct = Reference("Stock expiry isolated SKU");
        await stock.AddWarehouseAsync(warehouse,cancellationToken:token);
        await stock.AddWarehouseAsync(other,cancellationToken:token);
        await stock.AddProductAsync(product,cancellationToken:token);
        await stock.AddProductAsync(secondProduct,cancellationToken:token);

        await Receive(warehouse.Id,product.Id,1000,"2032-05-01");
        await Receive(warehouse.Id,product.Id,2000,"2032-05-02");
        await Receive(warehouse.Id,product.Id,3500,"2032-05-03");
        await Receive(warehouse.Id,product.Id,450,"");
        var emptied = await Receive(warehouse.Id,product.Id,5000,"2032-05-01");
        var beforeEmpty = await stock.GetBalanceAsync(new() { WarehouseId = warehouse.Id, ProductId = product.Id }, cancellationToken:token);
        await stock.PostWriteOffAsync(new()
        {
            WarehouseId = warehouse.Id, DocumentId = Id(), Reason = "Fixture depleted lot",
            Lines =
            {
                new StockMovementLine { ProductId = product.Id, QuantityMilli = 5000,
                    LotId = beforeEmpty.Lots.Single(lot => lot.ReceiptDocumentId == emptied).LotId }
            }
        },cancellationToken:token);
        await Receive(warehouse.Id,secondProduct.Id,19000,"2032-05-02");
        await Receive(other.Id,product.Id,7000,"2032-05-02");

        var balanceRequest = new GetBalanceRequest { WarehouseId = warehouse.Id, ProductId = product.Id };
        var syncRequest = new SyncStockRequest { WarehouseId = warehouse.Id };
        var originalBalance = await stock.GetBalanceAsync(balanceRequest,cancellationToken:token);
        var originalSync = await stock.SyncStockAsync(syncRequest,cancellationToken:token);
        var view = Request(warehouse.Id,product.Id,"2032-05-02");
        var snapshot = await stock.GetStockExpiryAsync(view,cancellationToken:token);
        Require(snapshot is { DatedNotExpiredQuantityMilli: 5500, ExpiredQuantityMilli: 1000, UndatedQuantityMilli: 450,
            EgaisSourceLineHeldQuantityMilli: 0, OperationalDate: "2032-05-02", Scope: StockExpiryScope.AllAccountedLots },
            "known/date inclusive, expired, undated, depleted and SKU isolation");
        Require(Free(snapshot) == originalBalance.QuantityMilli, "no reserves in the plain fixture");

        var dayLater = view.Clone();
        dayLater.OperationalDate = "2032-05-03";
        Require((await stock.GetStockExpiryAsync(dayLater,cancellationToken:token))
            is { DatedNotExpiredQuantityMilli: 3500, ExpiredQuantityMilli: 3000, UndatedQuantityMilli: 450 },
            "the boundary lot becomes expired on the next operational date");
        dayLater.OperationalDate = "2001-01-01";
        Require((await stock.GetStockExpiryAsync(dayLater,cancellationToken:token))
            is { DatedNotExpiredQuantityMilli: 6500, ExpiredQuantityMilli: 0, UndatedQuantityMilli: 450 },
            "an early operation date still classifies the current balance, not a historical snapshot");

        var scoped = view.Clone();
        scoped.Scope = StockExpiryScope.WithoutPackageTrace;
        Require(Free(await stock.GetStockExpiryAsync(scoped,cancellationToken:token)) == 6950,
            "lot without trace scope sees ordinary fixture");
        scoped.Scope = StockExpiryScope.MarkingTrackedLots;
        Require(Free(await stock.GetStockExpiryAsync(scoped,cancellationToken:token)) == 0,
            "an existing warehouse/product with no lots in this scope returns zero");
        scoped.Scope = StockExpiryScope.EgaisReferencedLots;
        Require(Free(await stock.GetStockExpiryAsync(scoped,cancellationToken:token)) == 0, "ordinary lot is not an EGAIS lot");

        await ExpectError(new Stock.StockClient(channel).GetStockExpiryAsync(view,cancellationToken:token).ResponseAsync,StatusCode.Unauthenticated);
        var manager = await Employee("manager");
        await ExpectError(manager.GetStockExpiryAsync(view,cancellationToken:token).ResponseAsync,StatusCode.PermissionDenied);
        var cashier = await Employee("cashier");
        Require((await cashier.GetStockExpiryAsync(view,cancellationToken:token)).Equals(snapshot), "cashier read role");
        var accountant = await Employee("accountant");
        Require((await accountant.GetStockExpiryAsync(view,cancellationToken:token)).Equals(snapshot), "accountant read role");
        var clerk = await Employee("stock_clerk");
        Require((await clerk.GetStockExpiryAsync(view,cancellationToken:token)).Equals(snapshot), "stock clerk read role");
        var otherView = view.Clone();
        otherView.WarehouseId = other.Id;
        Require((await cashier.GetStockExpiryAsync(otherView,cancellationToken:token))
            is { DatedNotExpiredQuantityMilli: 7000, ExpiredQuantityMilli: 0, UndatedQuantityMilli: 0 },
            "existing read role can query an explicitly selected other warehouse, without mixing the quantities");
        var empty = view.Clone();
        empty.WarehouseId = other.Id;
        empty.ProductId = secondProduct.Id;
        Require(Free(await cashier.GetStockExpiryAsync(empty,cancellationToken:token)) == 0, "existing warehouse and SKU with no balance");

        var invalid = view.Clone();
        invalid.OperationalDate = "2032-02-30";
        await ExpectError(stock.GetStockExpiryAsync(invalid,cancellationToken:token).ResponseAsync,StatusCode.InvalidArgument);
        invalid.OperationalDate = "";
        await ExpectError(stock.GetStockExpiryAsync(invalid,cancellationToken:token).ResponseAsync,StatusCode.InvalidArgument);
        invalid = view.Clone();
        invalid.Scope = StockExpiryScope.Unspecified;
        await ExpectError(stock.GetStockExpiryAsync(invalid,cancellationToken:token).ResponseAsync,StatusCode.InvalidArgument);
        invalid.Scope = (StockExpiryScope)99;
        await ExpectError(stock.GetStockExpiryAsync(invalid,cancellationToken:token).ResponseAsync,StatusCode.InvalidArgument);
        invalid = view.Clone();
        invalid.ProductId = Id();
        await ExpectError(stock.GetStockExpiryAsync(invalid,cancellationToken:token).ResponseAsync,StatusCode.NotFound);
        invalid = view.Clone();
        invalid.WarehouseId = Id();
        await ExpectError(stock.GetStockExpiryAsync(invalid,cancellationToken:token).ResponseAsync,StatusCode.NotFound);

        Require((await stock.GetBalanceAsync(balanceRequest,cancellationToken:token)).Equals(originalBalance)
            && (await stock.SyncStockAsync(syncRequest,cancellationToken:token)).Equals(originalSync),
            "expiry lookups never alter balance or stock cursor");
        Console.WriteLine("Stock expiry checked: operation date, expiry buckets, zero lots, SKU and warehouse isolation, read roles and no stock writes.");

        async Task<string> Receive(string location,string sku,long quantity,string date)
        {
            var id = Id();
            await stock.PostReceiptAsync(new()
            {
                DocumentId = id, WarehouseId = location,
                Lines = { new ReceiptLine { ProductId = sku, QuantityMilli = quantity, UnitCostKopecks = 100, ExpirationDate = date } }
            },cancellationToken:token);
            return id;
        }

        async Task<Stock.StockClient> Employee(string role)
        {
            var password = Guid.NewGuid().ToString();
            var employee = await accounts.CreateUserAsync(new()
            {
                Login = $"expiry-{Guid.NewGuid():N}"[..22], Password = password, Roles = { role }
            },cancellationToken:token);
            var session = await BenchmarkAccess.LoginAsync(channel,address,employee.Login,password,token);
            return new Stock.StockClient(BenchmarkAccess.Authorized(channel,session));
        }
    }

    internal static GetStockExpiryRequest Request(string warehouse,string product,string date,
        StockExpiryScope scope = StockExpiryScope.AllAccountedLots) =>
        new() { WarehouseId = warehouse, ProductId = product, OperationalDate = date, Scope = scope };

    internal static long Free(StockExpiryReply view) =>
        view.DatedNotExpiredQuantityMilli + view.ExpiredQuantityMilli + view.UndatedQuantityMilli;

    private static AddReferenceRequest Reference(string name) =>
        new() { Id = Id(), Name = name, SourceSystem = "stock_expiry_fixture", SourceId = Id() };

    private static string Id() => Guid.CreateVersion7().ToString();

    private static async Task ExpectError(Task task,StatusCode expected)
    {
        try { await task; }
        catch (RpcException error) when (error.StatusCode == expected) { return; }
        throw new InvalidOperationException($"Expected gRPC status {expected}.");
    }

    private static void Require(bool condition,string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

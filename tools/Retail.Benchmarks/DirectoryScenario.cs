using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Audit.V1;
using Retail.Inventory.V1;

internal static class DirectoryScenario
{
    public static async Task RunAsync(Uri address)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var stock = new Stock.StockClient(admin);
        var audit = new AuditJournal.AuditJournalClient(admin);
        var before = await audit.VerifyChainAsync(new VerifyChainRequest(), cancellationToken: token);
        Require(before.Valid, "existing audit chain");

        var organization = Reference("Организация");
        var otherOrganization = Reference("Организация");
        await stock.AddOrganizationAsync(organization, cancellationToken: token);
        await stock.AddOrganizationAsync(otherOrganization, cancellationToken: token);
        Require((await stock.AddOrganizationAsync(organization, cancellationToken: token)).Duplicate, "organization replay");
        var conflict = organization.Clone();
        conflict.Id = NewId();
        await ExpectErrorAsync(stock.AddOrganizationAsync(conflict, cancellationToken: token).ResponseAsync,
            StatusCode.AlreadyExists);

        var store = StoreFor(organization.Id);
        var otherStore = StoreFor(otherOrganization.Id);
        var orphan = StoreFor(NewId());
        await ExpectErrorAsync(stock.AddStoreAsync(orphan, cancellationToken: token).ResponseAsync, StatusCode.NotFound);
        await stock.AddStoreAsync(store, cancellationToken: token);
        await stock.AddStoreAsync(otherStore, cancellationToken: token);
        Require((await stock.AddStoreAsync(store, cancellationToken: token)).Duplicate, "store replay");
        var wrongOrganization = store.Clone();
        wrongOrganization.OrganizationId = otherOrganization.Id;
        await ExpectErrorAsync(stock.AddStoreAsync(wrongOrganization, cancellationToken: token).ResponseAsync,
            StatusCode.AlreadyExists);

        var product = Reference("Товар");
        var existing = Reference("Склад до привязки");
        await stock.AddProductAsync(product, cancellationToken: token);
        await stock.AddWarehouseAsync(existing, cancellationToken: token);
        var receipt = await stock.PostReceiptAsync(new PostReceiptRequest
        {
            DocumentId = NewId(), WarehouseId = existing.Id,
            Lines = { new ReceiptLine { ProductId = product.Id, QuantityMilli = 2500, UnitCostKopecks = 100 } }
        }, cancellationToken: token);
        var assignments = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => stock.AssignWarehouseStoreAsync(Assignment(existing.Id, store.Id), cancellationToken: token)
                .ResponseAsync));
        Require(assignments.Count(item => item.Id == existing.Id && !item.Duplicate) == 1, "concurrent warehouse assignment");
        Require((await stock.AddWarehouseAsync(existing, cancellationToken: token)).Duplicate, "older warehouse request replay");
        await ExpectErrorAsync(stock.AssignWarehouseStoreAsync(Assignment(existing.Id, otherStore.Id), cancellationToken: token)
            .ResponseAsync, StatusCode.FailedPrecondition);

        var linked = Reference("Склад на точке");
        linked.StoreId = NewId();
        await ExpectErrorAsync(stock.AddWarehouseAsync(linked, cancellationToken: token).ResponseAsync, StatusCode.NotFound);
        linked.StoreId = otherStore.Id;
        await stock.AddWarehouseAsync(linked, cancellationToken: token);
        Require((await stock.AddWarehouseAsync(linked, cancellationToken: token)).Duplicate, "linked warehouse replay");
        var wrongStore = linked.Clone();
        wrongStore.StoreId = store.Id;
        await ExpectErrorAsync(stock.AddWarehouseAsync(wrongStore, cancellationToken: token).ResponseAsync,
            StatusCode.AlreadyExists);
        await ExpectErrorAsync(new Stock.StockClient(channel).ListOrganizationsAsync(new ListOrganizationsRequest(),
            cancellationToken: token).ResponseAsync, StatusCode.Unauthenticated);

        var login = "directory-" + Guid.NewGuid().ToString("N")[..12];
        var password = Guid.NewGuid().ToString("N");
        await new Accounts.AccountsClient(admin).CreateUserAsync(new CreateUserRequest
        {
            Login = login, Password = password, Roles = { "cashier" }
        }, cancellationToken: token);
        var session = await BenchmarkAccess.LoginAsync(channel, address, login, password, token);
        var cashier = new Stock.StockClient(BenchmarkAccess.Authorized(channel, session));
        var organizations = await cashier.ListOrganizationsAsync(new ListOrganizationsRequest(), cancellationToken: token);
        Require(organizations.Organizations.Any(item => item.Id == organization.Id && item.SourceId == organization.SourceId),
            "organization source read");
        var stores = await cashier.ListStoresAsync(new ListStoresRequest { OrganizationId = organization.Id },
            cancellationToken: token);
        Require(stores.Stores.Count == 1 && stores.Stores[0].Id == store.Id && stores.Stores[0].OrganizationId == organization.Id
            && stores.Stores[0].SourceId == store.SourceId, "stores filtered by organization");
        var warehouses = await cashier.ListWarehousesAsync(new ListWarehousesRequest { StoreId = store.Id },
            cancellationToken: token);
        Require(warehouses.Warehouses.Count == 1 && warehouses.Warehouses[0].Id == existing.Id
            && warehouses.Warehouses[0].StoreId == store.Id && warehouses.Warehouses[0].SourceId == existing.SourceId,
            "warehouses filtered by store");
        var all = await cashier.ListWarehousesAsync(new ListWarehousesRequest(), cancellationToken: token);
        Require(all.Warehouses.Any(item => item.Id == existing.Id) && all.Warehouses.Any(item => item.Id == linked.Id),
            "unfiltered warehouse list stays compatible");
        await ExpectErrorAsync(cashier.AssignWarehouseStoreAsync(Assignment(existing.Id, store.Id),
            cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        var stockPage = await cashier.SyncStockAsync(new SyncStockRequest { WarehouseId = existing.Id }, cancellationToken: token);
        Require(stockPage.Items.Single(item => item.ProductId == product.Id).QuantityMilli == 2500, "sync after assignment");
        var balance = await cashier.GetBalanceAsync(new GetBalanceRequest { WarehouseId = existing.Id, ProductId = product.Id },
            cancellationToken: token);
        Require(balance.QuantityMilli == 2500 && balance.Lots.Single().ReceiptDocumentId == receipt.DocumentId,
            "existing warehouse movements and receipt lot preserved");

        var entries = await audit.ListEntriesAsync(new ListEntriesRequest { AfterPosition = before.CheckedEntries },
            cancellationToken: token);
        Require(entries.Entries.Count(item => item.Action == "inventory.warehouse_assigned" && item.SubjectId == existing.Id) == 1,
            "warehouse assignment audited once");
        Require(entries.Entries.Count(item => item.Action == "inventory.organization_added" && item.SubjectId == organization.Id) == 1
            && entries.Entries.Count(item => item.Action == "inventory.store_added" && item.SubjectId == store.Id) == 1,
            "directory creations audited once");
        Require((await audit.VerifyChainAsync(new VerifyChainRequest(), cancellationToken: token)).Valid, "directory audit chain");
        Console.WriteLine("Directory checks passed: organizations, stores, warehouse assignment, permissions, audit and stock sync.");
    }

    private static AddReferenceRequest Reference(string name) =>
        new() { Id = NewId(), Name = name, SourceSystem = "directory_test", SourceId = NewId() };

    private static AddStoreRequest StoreFor(string organization) =>
        new() { Id = NewId(), Name = "Точка", SourceSystem = "directory_test", SourceId = NewId(), OrganizationId = organization };

    private static AssignWarehouseStoreRequest Assignment(string warehouse, string store) =>
        new() { WarehouseId = warehouse, StoreId = store };

    private static string NewId() => Guid.CreateVersion7().ToString();

    private static async Task ExpectErrorAsync(Task response, StatusCode expected)
    {
        try
        {
            await response;
        }
        catch (RpcException exception) when (exception.StatusCode == expected)
        {
            return;
        }

        throw new InvalidOperationException($"Expected gRPC status {expected}.");
    }

    private static void Require(bool condition, string description)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Directory check failed: {description}.");
        }
    }
}

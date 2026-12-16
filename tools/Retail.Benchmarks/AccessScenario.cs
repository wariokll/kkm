using System.Security.Cryptography;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Audit.V1;
using Retail.Inventory.V1;
using Retail.Register;

internal static class AccessScenario
{
    public static async Task RunAsync(Uri address)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var accounts = new Accounts.AccountsClient(admin);
        var password = "test-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(18));
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var source = new FindUserBySourceRequest { SourceSystem = "test_import", SourceId = suffix };
        var first = await accounts.CreateUserAsync(new CreateUserRequest
        {
            Login = "cashier-a-" + suffix, Password = password, Roles = { "cashier" },
            SourceSystem = source.SourceSystem, SourceId = source.SourceId
        }, cancellationToken: token);
        var second = await CreateUserAsync("cashier-b", "cashier");
        var clerk = await CreateUserAsync("clerk", "stock_clerk");
        var mixed = await CreateUserAsync("combined", "cashier", "accountant");
        Require(first.Id != second.Id && first.Roles.SequenceEqual(second.Roles), "two distinct cashiers share a role");
        Require(mixed.Roles.Count == 2, "one user can hold more than one role");
        Require((await accounts.FindUserBySourceAsync(source, cancellationToken: token)).Equals(first)
            && second.SourceSystem == "local" && second.SourceId == second.Id, "imported and local user source keys");
        await ExpectErrorAsync(accounts.CreateUserAsync(new CreateUserRequest
        {
            Login = "conflict-" + suffix, Password = password, Roles = { "cashier" },
            SourceSystem = source.SourceSystem, SourceId = source.SourceId
        }, cancellationToken: token).ResponseAsync, StatusCode.AlreadyExists);
        await ExpectErrorAsync(accounts.CreateUserAsync(new CreateUserRequest
        {
            Login = "incomplete-" + suffix, Password = password, Roles = { "cashier" }, SourceSystem = source.SourceSystem
        }, cancellationToken: token).ResponseAsync, StatusCode.InvalidArgument);

        await ExpectErrorAsync(BenchmarkAccess.LoginAsync(channel, address, second.Login, "wrong-password", token),
            StatusCode.Unauthenticated);
        var session = await BenchmarkAccess.LoginAsync(channel, address, first.Login, password, token);
        Require(session.User.Equals(first), "session identity and source keys");
        var cashier = BenchmarkAccess.Authorized(channel, session);
        var stock = new Stock.StockClient(BenchmarkAccess.Authorized(channel,
            await BenchmarkAccess.LoginAsync(channel, address, clerk.Login, password, token)));
        var cashierStock = new Stock.StockClient(cashier);
        await ExpectErrorAsync(new Stock.StockClient(channel).ListWarehousesAsync(new ListWarehousesRequest(),
            cancellationToken: token).ResponseAsync, StatusCode.Unauthenticated);
        await ExpectErrorAsync(new Accounts.AccountsClient(cashier).CreateUserAsync(new CreateUserRequest(),
            cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        await ExpectErrorAsync(new Accounts.AccountsClient(cashier).FindUserBySourceAsync(source,
            cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        await ExpectErrorAsync(cashierStock.PostReceiptAsync(new PostReceiptRequest(),
            cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        await ExpectErrorAsync(cashierStock.PostCustomerReturnAsync(new PostStockReturnRequest(),
            cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        await ExpectErrorAsync(cashierStock.PostSupplierReturnAsync(new PostStockReturnRequest(),
            cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        await ExpectErrorAsync(cashierStock.PostWriteOffAsync(new PostWriteOffRequest(),
            cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        await ExpectErrorAsync(cashierStock.PostTransferAsync(new PostTransferRequest(),
            cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        await ExpectErrorAsync(cashierStock.PostInventoryCountAsync(new PostInventoryCountRequest(),
            cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        await ExpectErrorAsync(new Commercial.CommercialClient(cashier).PostRevaluationAsync(new PostRevaluationRequest(),
            cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        await ExpectErrorAsync(cashierStock.GetDocumentAsync(new GetDocumentRequest(),
            cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        await CheckRoleUpdatesAsync();

        var warehouse = Reference("Кассовый склад " + suffix);
        var otherWarehouse = Reference("Резервный склад " + suffix);
        var product = Reference("Чай " + suffix, DemoCatalog.BarcodeFor(RandomNumberGenerator.GetInt32(1, 1_000_000_000)));
        var other = Reference("Кофе " + suffix);
        await stock.AddWarehouseAsync(warehouse, cancellationToken: token);
        await stock.AddWarehouseAsync(otherWarehouse, cancellationToken: token);
        await stock.AddProductAsync(product, cancellationToken: token);
        await stock.AddProductAsync(other, cancellationToken: token);
        await stock.PostReceiptAsync(Receipt(warehouse.Id, product.Id, 5000), cancellationToken: token);
        await stock.PostReceiptAsync(Receipt(warehouse.Id, other.Id, 3000), cancellationToken: token);
        await stock.PostReceiptAsync(Receipt(otherWarehouse.Id, product.Id, 8000), cancellationToken: token);

        var page = await cashierStock.SyncStockAsync(new SyncStockRequest { WarehouseId = warehouse.Id, PageSize = 1 },
            cancellationToken: token);
        Require(page.HasMore && page.Items.Single().QuantityMilli == 5000, "first delta page");
        var next = await cashierStock.SyncStockAsync(new SyncStockRequest
        {
            WarehouseId = warehouse.Id, PageSize = 1, AfterRevision = page.NextRevision, CacheEpoch = page.CacheEpoch
        }, cancellationToken: token);
        Require(!next.HasMore && next.Items.Single().QuantityMilli == 3000 && next.NextRevision > page.NextRevision,
            "second delta page");
        var stale = await cashierStock.SyncStockAsync(new SyncStockRequest
        {
            WarehouseId = warehouse.Id, AfterRevision = next.NextRevision, CacheEpoch = NewId()
        }, cancellationToken: token);
        Require(stale.ResetRequired, "unrelated server cache epoch");

        var temporary = Directory.CreateTempSubdirectory("retail-stock-");
        try
        {
            var path = Path.Combine(temporary.FullName, "stock-cache.db");
            var cache = new StockCache(path);
            using var register = await RegisterSession.SignInAsync(address.AbsoluteUri, first.Login, password, token);
            Require((await register.ListWarehousesAsync(token)).Any(item => item.Id == warehouse.Id),
                "warehouse available to cashier");
            await register.SyncAsync(cache, warehouse.Id, token);
            await register.SyncAsync(cache, otherWarehouse.Id, token);
            Require(cache.Find(register.Origin, warehouse.Id, product.Barcode).Single().QuantityMilli == 5000,
                "server balance in the SQLite cache");
            Require(cache.Find(register.Origin, otherWarehouse.Id, product.Barcode).Single().QuantityMilli == 8000,
                "balances are isolated by warehouse");

            await stock.PostSaleAsync(new PostSaleRequest
            {
                DocumentId = NewId(), WarehouseId = warehouse.Id,
                Lines = { new SaleLine { ProductId = product.Id, QuantityMilli = 5000 } }
            }, cancellationToken: token);
            await register.SyncAsync(cache, warehouse.Id, token);
            Require(cache.Find(register.Origin, warehouse.Id, "ЧАЙ").Single().QuantityMilli == 0,
                "zero stock replaces the previous quantity");
            await register.SignOutAsync(token);

            using var secondRegister = await RegisterSession.SignInAsync(address.AbsoluteUri, second.Login, password, token);
            var reopened = new StockCache(path);
            await secondRegister.SyncAsync(reopened, warehouse.Id, token);
            Require(reopened.LastSync(secondRegister.Origin, warehouse.Id) is not null
                && reopened.Find(secondRegister.Origin, warehouse.Id, product.Barcode).Single().QuantityMilli == 0,
                "second cashier resumes persisted sync");
            await secondRegister.SignOutAsync(token);
        }
        finally
        {
            temporary.Delete(recursive: true);
        }

        await new Accounts.AccountsClient(cashier).LogoutAsync(new LogoutRequest(), cancellationToken: token);
        await ExpectErrorAsync(cashierStock.ListWarehousesAsync(new ListWarehousesRequest(), cancellationToken: token)
            .ResponseAsync, StatusCode.Unauthenticated);
        await CheckRegisterResumptionAsync();
        Console.WriteLine("Access and stock sync passed: role updates, register resumption, warehouse isolation, cursors and zero balances.");
        Console.WriteLine($"Acceptance warehouse: {warehouse.Name}. Test barcode: {product.Barcode}.");

        async Task<User> CreateUserAsync(string label, params string[] roles)
        {
            var request = new CreateUserRequest { Login = label + "-" + suffix, Password = password };
            request.Roles.AddRange(roles);
            return await accounts.CreateUserAsync(request, cancellationToken: token);
        }

        async Task CheckRegisterResumptionAsync()
        {
            var anonymous = new Accounts.AccountsClient(channel);
            var device = NewId();
            var signIn = new LoginRequest { Login = first.Login, Password = password, RegisterId = device };
            var firstRegister = await anonymous.LoginAsync(signIn, cancellationToken: token);
            signIn.Login = second.Login;
            var secondRegister = await anonymous.LoginAsync(signIn, cancellationToken: token);
            signIn.Login = clerk.Login;
            var clerkSession = await anonymous.LoginAsync(signIn, cancellationToken: token);
            Require(session.OfflineTicket is null && clerkSession.OfflineTicket is null
                && firstRegister.OfflineTicket is { Token.Length: 64 } firstTicket
                && firstTicket.ExpiresAtUnixSeconds - firstTicket.IssuedAtUnixSeconds == 8 * 60 * 60
                && secondRegister.OfflineTicket.Token != firstTicket.Token, "bounded tickets for two cashiers on one register");
            var firstRequest = new ResumeRegisterSessionRequest { RegisterId = device, Token = firstRegister.OfflineTicket.Token };
            var secondRequest = new ResumeRegisterSessionRequest { RegisterId = device, Token = secondRegister.OfflineTicket.Token };
            var wrongRegister = firstRequest.Clone();
            wrongRegister.RegisterId = NewId();
            await ExpectErrorAsync(anonymous.ResumeRegisterSessionAsync(wrongRegister, cancellationToken: token).ResponseAsync,
                StatusCode.Unauthenticated);
            var wrongToken = firstRequest.Clone();
            wrongToken.Token = secondRegister.Token;
            await ExpectErrorAsync(anonymous.ResumeRegisterSessionAsync(wrongToken, cancellationToken: token).ResponseAsync,
                StatusCode.Unauthenticated);
            var firstAccounts = new Accounts.AccountsClient(BenchmarkAccess.Authorized(channel, firstRegister));
            await firstAccounts.LogoutAsync(new LogoutRequest(), cancellationToken: token);
            await ExpectErrorAsync(firstAccounts.GetCurrentUserAsync(new GetCurrentUserRequest(), cancellationToken: token)
                .ResponseAsync, StatusCode.Unauthenticated);
            var resumedFirst = await anonymous.ResumeRegisterSessionAsync(firstRequest, cancellationToken: token);
            var resumedSecond = await anonymous.ResumeRegisterSessionAsync(secondRequest, cancellationToken: token);
            Require(resumedFirst.User.Equals(first) && resumedSecond.User.Equals(second) && resumedFirst.Token != firstRegister.Token
                && resumedFirst.OfflineTicket is null, "resumption preserves separate identities without extending the offline ticket");
            var change = new SetUserRolesRequest { UserId = second.Id, Roles = { "accountant", "cashier" }, ExpectedRoles = { "cashier" } };
            var updated = await accounts.SetUserRolesAsync(change, cancellationToken: token);
            var resumed = await anonymous.ResumeRegisterSessionAsync(secondRequest, cancellationToken: token);
            Require(resumed.User.Equals(updated), "resumption uses server-side roles at the time of the request");
            change.ExpectedRoles.Add("accountant");
            change.Roles.Remove("cashier");
            await accounts.SetUserRolesAsync(change, cancellationToken: token);
            await ExpectErrorAsync(anonymous.ResumeRegisterSessionAsync(secondRequest, cancellationToken: token).ResponseAsync,
                StatusCode.Unauthenticated);
            change.ExpectedRoles.Remove("cashier");
            change.Roles.Add("cashier");
            await accounts.SetUserRolesAsync(change, cancellationToken: token);
            await ExpectErrorAsync(anonymous.ResumeRegisterSessionAsync(secondRequest, cancellationToken: token).ResponseAsync,
                StatusCode.Unauthenticated);
            Require((await anonymous.ResumeRegisterSessionAsync(firstRequest, cancellationToken: token)).User.Id == first.Id,
                "revoking one member does not remove another cashier's ticket");
        }

        async Task CheckRoleUpdatesAsync()
        {
            var cashierAccounts = new Accounts.AccountsClient(cashier);
            var lookup = new FindUserByLoginRequest { Login = first.Login.ToUpperInvariant() };
            var grant = new SetUserRolesRequest
            {
                UserId = first.Id, Roles = { "stock_clerk", "cashier", "cashier" }, ExpectedRoles = { "cashier" }
            };
            await ExpectErrorAsync(cashierAccounts.FindUserByLoginAsync(lookup, cancellationToken: token).ResponseAsync,
                StatusCode.PermissionDenied);
            await ExpectErrorAsync(cashierAccounts.SetUserRolesAsync(grant, cancellationToken: token).ResponseAsync,
                StatusCode.PermissionDenied);
            await ExpectErrorAsync(accounts.FindUserByLoginAsync(new FindUserByLoginRequest { Login = "absent-" + suffix },
                cancellationToken: token).ResponseAsync, StatusCode.NotFound);
            var adminUser = await accounts.GetCurrentUserAsync(new GetCurrentUserRequest(), cancellationToken: token);
            using var administrator = await RegisterSession.SignInAsync(address.AbsoluteUri, adminUser.Login,
                Environment.GetEnvironmentVariable("RetailAdmin__Password")!, token);
            Require((await administrator.FindUserByLoginAsync(lookup.Login, token)).Equals(first), "lookup by login");
            var invalid = grant.Clone();
            invalid.Roles.Clear();
            await ExpectErrorAsync(administrator.SetUserRolesAsync(invalid, token), StatusCode.InvalidArgument);
            invalid.Roles.Add("unknown");
            await ExpectErrorAsync(administrator.SetUserRolesAsync(invalid, token), StatusCode.InvalidArgument);

            var audit = new AuditJournal.AuditJournalClient(admin);
            var baseline = await audit.VerifyChainAsync(new VerifyChainRequest(), cancellationToken: token);
            Require(baseline.Valid, "existing audit before role updates");
            var grants = await Task.WhenAll(Enumerable.Range(0, 4)
                .Select(_ => administrator.SetUserRolesAsync(grant, token)));
            Require(grants.All(user => user.Roles.SequenceEqual(new[] { "cashier", "stock_clerk" })
                && user.SourceId == first.SourceId && user.SourceSystem == first.SourceSystem), "stable grant and source identity");
            var current = await cashierAccounts.GetCurrentUserAsync(new GetCurrentUserRequest(), cancellationToken: token);
            Require(current.Equals(grants[0]), "role grant is visible in the existing cashier session");
            await cashierStock.AddWarehouseAsync(Reference("Temporary role test warehouse"), cancellationToken: token);

            var unrelated = await accounts.FindUserByLoginAsync(new FindUserByLoginRequest { Login = second.Login },
                cancellationToken: token);
            Require(unrelated.Equals(second), "the second cashier keeps the shared role");
            var stale = new SetUserRolesRequest
            {
                UserId = first.Id, Roles = { "accountant" }, ExpectedRoles = { "cashier" }
            };
            await ExpectErrorAsync(administrator.SetUserRolesAsync(stale, token), StatusCode.Aborted);
            Require((await administrator.FindUserByLoginAsync(first.Login, token)).Equals(grants[0]), "stale update does not overwrite roles");
            var revoke = new SetUserRolesRequest
            {
                UserId = first.Id, Roles = { "cashier" }, ExpectedRoles = { "stock_clerk", "cashier" }
            };
            Require((await administrator.SetUserRolesAsync(revoke, token)).Equals(first), "remove one role");
            Require((await administrator.SetUserRolesAsync(revoke, token)).Equals(first), "repeated removal is acknowledged");
            await ExpectErrorAsync(cashierStock.AddWarehouseAsync(Reference("Revoked role test warehouse"),
                cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
            Require((await cashierAccounts.GetCurrentUserAsync(new GetCurrentUserRequest(), cancellationToken: token))
                .Equals(first), "role removal is visible in the existing session");
            var entries = await audit.ListEntriesAsync(new ListEntriesRequest
            {
                AfterPosition = baseline.CheckedEntries, PageSize = 100
            }, cancellationToken: token);
            var roleChanges = entries.Entries.Where(item => item.SubjectId == first.Id
                && item.Action == "access.user_roles_changed").ToArray();
            Require(roleChanges.Length == 2 && roleChanges.All(item => item.ActorId == adminUser.Id),
                "audit records one grant and one removal attributed to the administrator");
            await administrator.SignOutAsync(token);
        }
    }

    private static AddReferenceRequest Reference(string name, string barcode = "") =>
        new() { Id = NewId(), Name = name, SourceSystem = "access-test", SourceId = NewId(), Barcode = barcode };

    private static PostReceiptRequest Receipt(string warehouse, string product, long quantity) => new()
    {
        DocumentId = NewId(), WarehouseId = warehouse,
        Lines = { new ReceiptLine { ProductId = product, QuantityMilli = quantity } }
    };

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

    private static void Require(bool condition, string scenario)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Access/stock check failed: {scenario}.");
        }
    }
}

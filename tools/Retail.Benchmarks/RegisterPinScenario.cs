using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Inventory.V1;
using Retail.Register;

internal static class RegisterPinScenario
{
    internal static async Task RunAsync(Uri address)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var accounts = new Accounts.AccountsClient(channel);
        var adminAccess = await BenchmarkAccess.AdminAsync(channel, address, token);
        var admin = new Accounts.AccountsClient(adminAccess);
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var register = Guid.CreateVersion7();
        var otherRegister = Guid.CreateVersion7();
        var registerRequest = new ProvisionRegisterTerminalRequest { RegisterId = register.ToString() };
        var cashier = await admin.CreateUserAsync(new CreateUserRequest
        {
            Login = "pin-cash-" + suffix, Password = Guid.NewGuid().ToString(), Roles = { "cashier", "admin" }
        }, cancellationToken: token);
        var manager = await admin.CreateUserAsync(new CreateUserRequest
        {
            Login = "pin-man-" + suffix, Password = Guid.NewGuid().ToString(), Roles = { "manager" }
        }, cancellationToken: token);
        var other = await admin.CreateUserAsync(new CreateUserRequest
        {
            Login = "pin-other-" + suffix, Password = Guid.NewGuid().ToString(), Roles = { "cashier" }
        }, cancellationToken: token);

        var cashierName = "Кассир " + suffix;
        var managerName = "Менеджер " + suffix;
        var oneDigit = "0";
        var longPin = "00" + new string('1', 140);
        var key = (await admin.ProvisionRegisterTerminalAsync(registerRequest, cancellationToken: token)).TerminalKey;
        var otherKey = (await admin.ProvisionRegisterTerminalAsync(new ProvisionRegisterTerminalRequest { RegisterId = otherRegister.ToString() },
            cancellationToken: token)).TerminalKey;
        await Expect(admin.SetRegisterPinAsync(new SetRegisterPinRequest { UserId = cashier.Id, Pin = "", DisplayName = cashierName },
            cancellationToken: token).ResponseAsync, StatusCode.InvalidArgument);
        await Expect(admin.SetRegisterPinAsync(new SetRegisterPinRequest { UserId = cashier.Id, Pin = "١٢", DisplayName = cashierName },
            cancellationToken: token).ResponseAsync, StatusCode.InvalidArgument);
        await admin.SetRegisterPinAsync(new SetRegisterPinRequest { UserId = cashier.Id, Pin = oneDigit, DisplayName = cashierName },
            cancellationToken: token);
        await admin.SetRegisterPinAsync(new SetRegisterPinRequest { UserId = manager.Id, Pin = longPin, DisplayName = managerName },
            cancellationToken: token);

        await Expect(RegisterSession.ListPinEmployeesAsync(address, register, otherKey, token), StatusCode.Unauthenticated);
        await Expect(accounts.RegisterPinListAsync(new RegisterPinListRequest { RegisterId = register.ToString() },
            cancellationToken: token).ResponseAsync, StatusCode.Unauthenticated);
        var listed = await RegisterSession.ListPinEmployeesAsync(address, register, key, token);
        Require(listed.Single(e => e.Id == cashier.Id).Roles.SequenceEqual(["cashier"]), "cashier card omits administrative rights");
        Require(listed.Single(e => e.Id == cashier.Id).DisplayName == cashierName, "name is not back-office login");
        Require(listed.Single(e => e.Id == manager.Id).Roles.SequenceEqual(["manager"]), "manager card");
        Require(listed.All(e => e.Id != other.Id), "no roster entry without PIN");

        var cashierRaw = await RawLogin(register, key, cashier.Id, oneDigit);
        var cashierApi = new Accounts.AccountsClient(BenchmarkAccess.Authorized(channel, cashierRaw));
        await Expect(cashierApi.ProvisionRegisterTerminalAsync(registerRequest, cancellationToken: token).ResponseAsync,
            StatusCode.PermissionDenied);
        await Expect(cashierApi.SetRegisterPinAsync(new SetRegisterPinRequest { UserId = cashier.Id, Pin = "1", DisplayName = cashierName },
            cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        var validFirst = await cashierApi.GetCurrentUserAsync(new GetCurrentUserRequest(), cancellationToken: token);
        Require(validFirst.Roles.SequenceEqual(["cashier"]), "refresh does not restore admin");
        var cashierStock = new Stock.StockClient(BenchmarkAccess.Authorized(channel, cashierRaw));
        await Expect(cashierStock.SubmitRegisterSaleAsync(new SubmitRegisterSaleRequest
        {
            ReceiptId = Guid.CreateVersion7().ToString(), RegisterId = otherRegister.ToString()
        }, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        await Expect(cashierStock.ApproveRegisterReturnAsync(new ApproveRegisterReturnRequest(), cancellationToken: token).ResponseAsync,
            StatusCode.PermissionDenied);

        using var userSession = await RegisterSession.LoginWithPinAsync(address, register, key, cashier.Id, oneDigit, token);
        Require(userSession.CanWorkOffline && userSession.User.Login == cashierName, "current cashier can work offline under alias");
        using var managerSession = await RegisterSession.LoginManagerWithPinAsync(address, register, key, manager.Id, longPin, token);
        Require(!managerSession.CanWorkOffline && managerSession.User.Roles.SequenceEqual(["manager"]), "manager online-only and scoped");
        await Expect(managerSession.ApproveReturnAsync(new ApproveRegisterReturnRequest
        {
            CashierId = cashier.Id, Receipt = new SubmitRegisterReturnRequest
            {
                ReceiptId = Guid.CreateVersion7().ToString(), OriginalReceiptId = Guid.CreateVersion7().ToString(),
                RegisterId = otherRegister.ToString(), TotalKopecks = 100, VatKopecks = 0
            }
        }, token), StatusCode.PermissionDenied);
        await Expect(RegisterSession.LoginWithPinAsync(address, register, key, manager.Id, longPin, token), StatusCode.Unauthenticated);

        foreach (var _ in Enumerable.Range(0, 5))
            await Expect(RawLogin(register, key, cashier.Id, "1"), StatusCode.Unauthenticated);
        await Expect(RawLogin(otherRegister, otherKey, cashier.Id, oneDigit), StatusCode.ResourceExhausted);
        await admin.SetRegisterPinAsync(new SetRegisterPinRequest { UserId = cashier.Id, Pin = oneDigit, DisplayName = cashierName },
            cancellationToken: token);
        await Expect(cashierApi.GetCurrentUserAsync(new GetCurrentUserRequest(), cancellationToken: token).ResponseAsync,
            StatusCode.Unauthenticated);
        Require((await RawLogin(register, key, cashier.Id, oneDigit)).User.Id == cashier.Id, "explicit reset clears failure window");
        var rotated = (await admin.ProvisionRegisterTerminalAsync(registerRequest, cancellationToken: token)).TerminalKey;
        await Expect(RegisterSession.ListPinEmployeesAsync(address, register, key, token), StatusCode.Unauthenticated);
        var alive = await RawLogin(register, rotated, cashier.Id, oneDigit);
        await admin.RevokeRegisterPinAsync(new RevokeRegisterPinRequest { UserId = cashier.Id }, cancellationToken: token);
        await Expect(new Accounts.AccountsClient(BenchmarkAccess.Authorized(channel, alive))
            .GetCurrentUserAsync(new GetCurrentUserRequest(), cancellationToken: token).ResponseAsync, StatusCode.Unauthenticated);
        await admin.RevokeRegisterTerminalAsync(registerRequest, cancellationToken: token);
        await Expect(RegisterSession.ListPinEmployeesAsync(address, register, rotated, token), StatusCode.Unauthenticated);
        await admin.RevokeRegisterTerminalAsync(new ProvisionRegisterTerminalRequest { RegisterId = otherRegister.ToString() },
            cancellationToken: token);
        await admin.RevokeRegisterPinAsync(new RevokeRegisterPinRequest { UserId = manager.Id }, cancellationToken: token);
        Console.WriteLine("Register PIN checks passed: terminal enrolment, role scope, leading zero, 1/142 digits, limits and immediate revocation.");

        Task<Session> RawLogin(Guid id, string terminal, string user, string pin) =>
            accounts.RegisterPinLoginAsync(new RegisterPinLoginRequest
            {
                RegisterId = id.ToString(), TerminalKey = terminal, UserId = user, Pin = pin
            }, cancellationToken: token).ResponseAsync;
    }

    private static async Task Expect(Task task, StatusCode status)
    {
        try { await task; }
        catch (RpcException error) when (error.StatusCode == status) { return; }
        throw new InvalidOperationException($"Expected gRPC status {status}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

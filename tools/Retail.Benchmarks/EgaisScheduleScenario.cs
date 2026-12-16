using System.Globalization;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Egais.V1;
using Retail.Integrations.V1;
using Retail.Inventory.V1;

internal static class EgaisScheduleScenario
{
    private const string Connection = "schedule";

    public static async Task RunAsync(Uri address, int emulatorPort)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        var token = limit.Token;
        var fixture = new UtmEmulator("030000100011");
        fixture.AddExtraWaybillLinks(25);
        await using var application = fixture.CreateHost(emulatorPort);
        await application.StartAsync(token);
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var stock = new Stock.StockClient(admin);
        var exchange = new IntegrationExchange.IntegrationExchangeClient(admin);
        var adminInbox = new EgaisInbox.EgaisInboxClient(admin);
        var clerk = await EmployeeAsync("stock_clerk");
        var cashier = await EmployeeAsync("cashier");
        var read = new GetEgaisRegisterScheduleRequest { Connection = Connection };
        var primary = await AddWarehouseAsync("Scheduled receiving");
        var secondary = await AddWarehouseAsync("Scheduled stockroom");
        var request = new SetEgaisRegisterScheduleRequest
        {
            Connection = Connection, IntervalMinutes = 90, Enabled = true, WarehouseIds = { primary, secondary }
        };
        await ExpectErrorAsync(adminInbox.GetRegisterScheduleAsync(read, cancellationToken: token).ResponseAsync, StatusCode.NotFound);
        await ExpectErrorAsync(cashier.GetRegisterScheduleAsync(read, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        await ExpectErrorAsync(clerk.SetRegisterScheduleAsync(request, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        var changed = request.Clone();
        changed.IntervalMinutes = 59;
        await ExpectErrorAsync(Set(changed), StatusCode.InvalidArgument);
        changed = request.Clone();
        changed.WarehouseIds[0] = NewId();
        await ExpectErrorAsync(Set(changed), StatusCode.NotFound);

        var enabled = await Set(request);
        var noRule = await WaitAsync(schedule => schedule.StatusCode == "register-rule-unavailable");
        Require(enabled.Id == noRule.Id && noRule.LatestRun is null && fixture.RegisterPosts == 0,
            "a schedule without an active rule has no external side effect");
        var off = request.Clone();
        off.Enabled = false;
        Require((await Set(off)) is { Enabled: false, NextRunAtUtc.Length: 0 }, "admin can suspend a schedule");
        await exchange.PublishRuleAsync(new IntegrationRule
        {
            Id = NewId(), Adapter = "egais-utm", Operation = "query-register-balance", Enabled = true, EffectiveFrom = "2020-01-01"
        }, cancellationToken: token);

        var same = request.Clone();
        same.WarehouseIds.Clear();
        same.WarehouseIds.Add(new[] { secondary, primary });
        var configured = await Task.WhenAll(Set(request), Set(same));
        Require(configured.All(schedule => schedule.Id == enabled.Id), "configuration repeats preserve the schedule identity");
        var awaiting = await WaitAsync(schedule => schedule.LatestRun?.Status == EgaisRegisterStatus.AwaitingReply);
        var run = awaiting.LatestRun;
        Require(run is { Scheduled: true, TransportId.Length: > 0 } && run.WarehouseIds.Count == 2 && fixture.RegisterPosts == 1
            && DateTimeOffset.Parse(awaiting.NextRunAtUtc, CultureInfo.InvariantCulture) > DateTimeOffset.UtcNow.AddMinutes(85),
            "the scheduler adds one request for both warehouses and records the cadence");
        var manual = new RequestEgaisRegisterBalanceRequest
        {
            Id = NewId(), Connection = Connection, BusinessDate = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            WarehouseIds = { primary }
        };
        await ExpectErrorAsync(clerk.RequestRegisterBalanceAsync(manual, cancellationToken: token).ResponseAsync, StatusCode.ResourceExhausted);
        fixture.AddRegisterReply(null, DateTimeOffset.UtcNow.AddDays(-1));
        fixture.AddRegisterReply(Guid.NewGuid(), DateTimeOffset.UtcNow);
        fixture.AddRegisterReply(null, DateTimeOffset.UtcNow);
        var ready = await WaitAsync(schedule => schedule.LatestRun?.Status == EgaisRegisterStatus.Ready);
        var report = await clerk.GetRegisterBalanceAsync(new GetEgaisRegisterBalanceRequest { Connection = Connection, Id = run.Id },
            cancellationToken: token);
        Require(ready.LatestRun.Id == run.Id && report is { Scheduled: true, LineCount: 4, Lines.Count: 4 }
            && report.Lines.All(line => line.Status == EgaisRegisterLineStatus.OnlyEgais)
            && (await clerk.ListWaybillsAsync(new ListEgaisWaybillsRequest { Connection = Connection }, cancellationToken: token)).Waybills.Count == 0,
            "a clerk can read the scheduled report and polling never imports unrelated waybills");
        var repeated = await Set(same);
        Require(repeated.NextRunAtUtc == ready.NextRunAtUtc && repeated.LatestRun.Id == report.Id && fixture.RegisterPosts == 1,
            "a repeated setting change does not restart the cadence or dispatch");
        var stopped = await Set(off);
        Require(!stopped.Enabled && stopped.LatestRun.Id == report.Id, "stopping keeps the existing report");
        Console.WriteLine("EGAIS schedule passed: roles, rule dependency, one POST, automatic paged collection, shared reconciliation and suspension.");

        Task<EgaisRegisterSchedule> Set(SetEgaisRegisterScheduleRequest command) =>
            adminInbox.SetRegisterScheduleAsync(command, cancellationToken: token).ResponseAsync;

        async Task<EgaisRegisterSchedule> WaitAsync(Func<EgaisRegisterSchedule, bool> condition)
        {
            while (true)
            {
                var status = await clerk.GetRegisterScheduleAsync(read, cancellationToken: token);
                if (condition(status))
                {
                    return status;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(100), token);
            }
        }

        async Task<string> AddWarehouseAsync(string name)
        {
            var id = NewId();
            await stock.AddWarehouseAsync(new AddReferenceRequest
            {
                Id = id, Name = name, SourceSystem = "egais_schedule_fixture", SourceId = id
            }, cancellationToken: token);
            return id;
        }

        async Task<EgaisInbox.EgaisInboxClient> EmployeeAsync(string role)
        {
            var login = $"egais-s-{Guid.NewGuid():N}"[..25];
            var password = Guid.NewGuid().ToString("N");
            await new Accounts.AccountsClient(admin).CreateUserAsync(new CreateUserRequest { Login = login, Password = password,
                Roles = { role } }, cancellationToken: token);
            var session = await BenchmarkAccess.LoginAsync(channel, address, login, password, token);
            return new EgaisInbox.EgaisInboxClient(BenchmarkAccess.Authorized(channel, session));
        }
    }

    private static string NewId() => Guid.CreateVersion7().ToString();

    private static async Task ExpectErrorAsync(Task task, StatusCode status)
    {
        try
        {
            await task;
        }
        catch (RpcException failure) when (failure.StatusCode == status)
        {
            return;
        }
        throw new InvalidOperationException($"Expected gRPC status {status}.");
    }

    private static void Require(bool passed, string expectation)
    {
        if (!passed)
        {
            throw new InvalidOperationException($"EGAIS schedule acceptance failed: {expectation}.");
        }
    }
}

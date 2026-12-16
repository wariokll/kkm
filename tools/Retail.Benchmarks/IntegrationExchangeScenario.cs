using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Audit.V1;
using Retail.Integrations.V1;

internal static class IntegrationExchangeScenario
{
    public static async Task RunAsync(Uri address)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var exchange = new IntegrationExchange.IntegrationExchangeClient(admin);
        var accounts = new Accounts.AccountsClient(admin);
        var audit = new AuditJournal.AuditJournalClient(admin);
        var adminUser = await accounts.GetCurrentUserAsync(new GetCurrentUserRequest(), cancellationToken: token);
        var before = await audit.VerifyChainAsync(new VerifyChainRequest(), cancellationToken: token);

        const string firstDate = "2030-01-01";
        const string nextDate = "2030-02-01";
        const string disabledDate = "2030-03-01";
        var first = Rule("echo", firstDate, "version-one");
        var second = Rule("echo", nextDate, "version-two");
        var disabled = Rule("echo", disabledDate, "", enabled: false);
        Require((await Publish(first)).Equals(first) && (await Publish(first)).Equals(first), "exact repeat of rule publication");
        Require((await Publish(second)).Equals(second) && (await Publish(disabled)).Equals(disabled), "scheduled rule revisions");
        await ExpectErrorAsync(Publish(Rule("echo", firstDate, "another-rule")), StatusCode.AlreadyExists);
        var changed = first.Clone();
        changed.Configuration = ByteString.CopyFromUtf8("changed");
        await ExpectErrorAsync(Publish(changed), StatusCode.AlreadyExists);
        await ExpectErrorAsync(Resolve("echo", "2029-12-31"), StatusCode.NotFound);
        Require((await Resolve("echo", "2030-01-31")).Equals(first) && (await Resolve("echo", nextDate)).Equals(second)
            && !(await Resolve("echo", disabledDate)).Enabled, "date selects the applicable rule including a disabled revision");

        var request = Request("echo", firstDate, "test-fixture");
        var anonymous = new IntegrationExchange.IntegrationExchangeClient(channel);
        await ExpectErrorAsync(anonymous.EnqueueAsync(request, cancellationToken: token).ResponseAsync, StatusCode.Unauthenticated);
        var password = Guid.NewGuid().ToString("N");
        var cashier = await accounts.CreateUserAsync(new CreateUserRequest
        {
            Login = $"exchange-{Guid.NewGuid():N}"[..25], Password = password, Roles = { "cashier" }
        }, cancellationToken: token);
        var session = await BenchmarkAccess.LoginAsync(channel, address, cashier.Login, password, token);
        var cashierExchange = new IntegrationExchange.IntegrationExchangeClient(BenchmarkAccess.Authorized(channel, session));
        await ExpectErrorAsync(cashierExchange.EnqueueAsync(request, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        await ExpectErrorAsync(cashierExchange.PublishRuleAsync(first, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        await ExpectErrorAsync(Enqueue(Request("echo", disabledDate)), StatusCode.FailedPrecondition);
        await ExpectErrorAsync(Enqueue(Request("unknown", firstDate)), StatusCode.FailedPrecondition);

        var repeats = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Enqueue(request)));
        Require(repeats.Count(reply => !reply.Duplicate) == 1
            && repeats.All(reply => reply.Operation.Id == request.Id && reply.Operation.RuleId == first.Id
                && reply.Operation.RequestedBy == adminUser.Id), "concurrent enqueue preserves one operation, rule and author");
        var edited = request.Clone();
        edited.Payload = ByteString.CopyFromUtf8("different");
        await ExpectErrorAsync(Enqueue(edited), StatusCode.AlreadyExists);
        var accepted = await WaitAsync(request.Id, ExchangeStatus.Succeeded);
        Require(accepted.Result.Equals(request.Payload) && accepted.Attempts == 1 && accepted.RuleId == first.Id, "emulated echo");
        Require((await Enqueue(request)).Operation.Equals(accepted), "retry after completion returns the same result");
        await ExpectErrorAsync(cashierExchange.GetOperationAsync(new GetIntegrationOperationRequest
        {
            Id = request.Id
        }, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);

        await Publish(Rule("recover", firstDate));
        var recovery = Request("recover", firstDate, "retry-me");
        await Enqueue(recovery);
        var recovered = await WaitAsync(recovery.Id, ExchangeStatus.Succeeded);
        Require(recovered.Attempts == 2 && recovered.Result.Equals(recovery.Payload), "transient failure repeats the same operation");
        var history = await History(recovery.Id, 0, 2);
        Require(history.HasMore && history.Entries.Select(row => row.Status).SequenceEqual(new[] { ExchangeStatus.Queued, ExchangeStatus.Running }),
            "first journal page");
        var next = await History(recovery.Id, history.Entries[^1].Position, 10);
        Require(!next.HasMore && next.Entries.Select(row => row.Code).SequenceEqual(
            new[] { "emulator-unavailable", "attempt-started", "emulator-accepted" })
            && next.Entries.Select(row => row.Attempt).SequenceEqual(new[] { 1, 2, 2 }), "remaining journal page and retry order");

        await Publish(Rule("reconcile", firstDate));
        var uncertain = Request("reconcile", firstDate, "reconcile-me");
        await Enqueue(uncertain);
        var reconciled = await WaitAsync(uncertain.Id, ExchangeStatus.Succeeded);
        var attempts = await History(uncertain.Id, 0, 0);
        Require(reconciled.Attempts == 3 && reconciled.ResultCode == "emulator-reconciled"
            && reconciled.Result.Equals(uncertain.Payload)
            && attempts.Entries.Any(entry => entry.Code == "adapter-outcome-unknown"),
            "an unknown outcome stays subject to reconciliation through a later temporary error");

        await Publish(Rule("reject", firstDate));
        var rejection = Request("reject", firstDate);
        await Enqueue(rejection);
        var rejected = await WaitAsync(rejection.Id, ExchangeStatus.Rejected);
        Require(rejected.Attempts == 1 && rejected.ResultCode == "emulator-rejected", "permanent refusal stops processing");
        await Publish(Rule("check-secret", firstDate, secret: "exchange_acceptance"));
        await Publish(Rule("check-secret", nextDate, secret: "exchange_missing"));
        var configured = Request("check-secret", firstDate);
        var missing = Request("check-secret", nextDate);
        await Enqueue(configured);
        await Enqueue(missing);
        var available = await WaitAsync(configured.Id, ExchangeStatus.Succeeded);
        var review = await WaitAsync(missing.Id, ExchangeStatus.NeedsReview);
        Require(available.ResultCode == "secret-available" && available.Result.IsEmpty && review.ResultCode == "secret-unavailable"
            && review.Result.IsEmpty, "secret reference resolves only at delivery");

        var journal = await audit.ListEntriesAsync(new ListEntriesRequest
        {
            AfterPosition = before.CheckedEntries, PageSize = 100
        }, cancellationToken: token);
        var posted = journal.Entries.Where(entry => entry.SubjectId == request.Id).ToArray();
        Require(posted.Length == 1 && posted[0].ActorId == adminUser.Id && posted[0].Action == "integration.operation_queued",
            "submission is audited once under the original user");
        Require((await audit.VerifyChainAsync(new VerifyChainRequest(), cancellationToken: token)).Valid, "audit chain remains valid");
        Console.WriteLine("Integration exchange passed: dated rules, roles, concurrent replay, retry journal, refusal, secret references and audit.");

        Task<IntegrationRule> Publish(IntegrationRule rule) => exchange.PublishRuleAsync(rule, cancellationToken: token).ResponseAsync;
        Task<IntegrationRule> Resolve(string operation, string date) => exchange.ResolveRuleAsync(new ResolveIntegrationRuleRequest
        {
            Adapter = "emulator", Operation = operation, BusinessDate = date
        }, cancellationToken: token).ResponseAsync;
        Task<EnqueueIntegrationReply> Enqueue(EnqueueIntegrationRequest body) =>
            exchange.EnqueueAsync(body, cancellationToken: token).ResponseAsync;
        Task<ListIntegrationHistoryReply> History(string id, long after, int page) =>
            exchange.ListHistoryAsync(new ListIntegrationHistoryRequest { Id = id, AfterPosition = after, PageSize = page },
                cancellationToken: token).ResponseAsync;

        async Task<IntegrationOperation> WaitAsync(string id, ExchangeStatus expected)
        {
            while (true)
            {
                var operation = await exchange.GetOperationAsync(new GetIntegrationOperationRequest { Id = id }, cancellationToken: token);
                if (operation.Status is not (ExchangeStatus.Queued or ExchangeStatus.Running))
                {
                    Require(operation.Status == expected, $"expected {expected}, received {operation.Status}");
                    return operation;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(80), token);
            }
        }
    }

    private static IntegrationRule Rule(string operation, string date, string configuration = "", bool enabled = true, string secret = "") =>
        new()
        {
            Id = Guid.CreateVersion7().ToString(), Adapter = "emulator", Operation = operation, EffectiveFrom = date, Enabled = enabled,
            Configuration = ByteString.CopyFromUtf8(configuration), SecretReference = secret
        };

    private static EnqueueIntegrationRequest Request(string operation, string date, string payload = "") =>
        new()
        {
            Id = Guid.CreateVersion7().ToString(), Adapter = "emulator", Operation = operation, BusinessDate = date,
            Payload = ByteString.CopyFromUtf8(payload)
        };

    private static async Task ExpectErrorAsync(Task task, StatusCode code)
    {
        try
        {
            await task;
        }
        catch (RpcException problem) when (problem.StatusCode == code)
        {
            return;
        }
        throw new InvalidOperationException($"Expected gRPC status {code}.");
    }

    private static void Require(bool condition, string description)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Integration acceptance failed: {description}.");
        }
    }
}

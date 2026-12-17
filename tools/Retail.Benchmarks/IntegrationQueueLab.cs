using System.Diagnostics;
using Grpc.Core;
using Grpc.Net.Client;
using Npgsql;
using Retail.Access.V1;
using Retail.Integrations.V1;

internal static class IntegrationQueueLab
{
    internal static async Task RunAsync(Uri address, string office)
    {
        if (Environment.GetEnvironmentVariable("KKM_EXCHANGE_QUEUE_LAB") != "disposable-loopback" ||
            address.Scheme != "http" || address.Host != "127.0.0.1")
            throw new InvalidOperationException("Run the queue scenario only on the isolated loopback fixture.");
        var cs = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ConnectionStrings__Journal"));
        if (cs.Host != "127.0.0.1" || cs.Database != "exchange_queue_fixture" || cs.Username != "exchange_queue_fixture")
            throw new InvalidOperationException("The queue fixture requires its own empty disposable database.");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        await using var db = new NpgsqlConnection(cs.ConnectionString);
        await db.OpenAsync(ct);
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.LoginAsync(channel, address, Environment.GetEnvironmentVariable("RetailAdmin__Login")!,
            Environment.GetEnvironmentVariable("RetailAdmin__Password")!, ct);
        var invoker = BenchmarkAccess.Authorized(channel, admin);
        var api = new IntegrationExchange.IntegrationExchangeClient(invoker);
        var accounts = new Accounts.AccountsClient(invoker);
        var user = await accounts.GetCurrentUserAsync(new(), cancellationToken: ct);
        var password = Guid.NewGuid().ToString("N");
        var cashier = await accounts.CreateUserAsync(new CreateUserRequest
        {
            Login = "queue-fixture-cashier", Password = password, Roles = { "cashier" }
        }, cancellationToken: ct);
        var denied = new IntegrationExchange.IntegrationExchangeClient(BenchmarkAccess.Authorized(channel,
            await BenchmarkAccess.LoginAsync(channel, address, cashier.Login, password, ct)));

        const string date = "2030-01-15";
        const string secret = "never-include-this-queue-lab-secret";
        var first = await Seed("emulator", "echo", 1, date, "");
        var second = await Seed("egais-utm", "receive-waybills", 2, date, "attempt-started");
        var third = await Seed("egais-utm", "receive-waybills", 5, date, secret);
        var fourth = await Seed("gis-mt", "write-off", 4, date, "gis-mt-rejected");
        _ = await Seed("emulator", "echo", 1, "2030-01-16", "");
        var initial = await Fingerprint();
        var request = new ListIntegrationOperationsRequest { FromDate = date, ThroughDate = date, PageSize = 1 };
        await Refused(denied, request, StatusCode.PermissionDenied);
        await Refused(new IntegrationExchange.IntegrationExchangeClient(channel), request, StatusCode.Unauthenticated);
        var invalid = request.Clone(); invalid.ThroughDate = "2030-12-01";
        await Refused(api, invalid, StatusCode.InvalidArgument);
        var badCursor = request.Clone(); badCursor.AfterPosition = 999;
        await Refused(api, badCursor, StatusCode.InvalidArgument);

        var page = await Page(request);
        Check(page.Entries.Single().Id == first.ToString() && page.NextAfterPosition > 0 && page.SnapshotUtc.EndsWith('Z'),
            "first page and both bounds");
        var completeCurrent = request.Clone(); completeCurrent.PageSize = 10;
        var pending = await Page(completeCurrent);
        Check(pending.Entries.Select(row => row.Status).SequenceEqual(
            new[] { ExchangeStatus.Queued, ExchangeStatus.Running, ExchangeStatus.NeedsReview }), "default operational statuses");
        var filter = request.Clone();
        filter.Adapter = "egais-utm"; filter.Operation = "receive-waybills"; filter.Statuses.Add(ExchangeStatus.NeedsReview);
        var filtered = await Page(filter);
        Check(filtered.Entries.Single().Id == third.ToString() && filtered.Entries[0].Code == "other" &&
            !filtered.ToString().Contains(secret, StringComparison.Ordinal), "matched exact adapter/operation and redacted private code");
        filter.Operation = "receive";
        Check((await Page(filter)).Entries.Count == 0, "not a prefix filter");
        Check(initial == await Fingerprint(), "queue listing did not write the queue, history, audit or sessions");

        await Query("UPDATE integration_exchange SET status=3, lease_id=NULL, code='emulator-accepted' WHERE id=$1", second);
        var late = await Seed("emulator", "echo", 1, date, "");
        var sequel = request.Clone();
        sequel.AfterPosition = page.NextAfterPosition;
        sequel.SnapshotUtc = page.SnapshotUtc;
        sequel.SnapshotMaxPosition = page.SnapshotMaxPosition;
        var tail = await Page(sequel);
        Check(tail.Entries.Single().Id == third.ToString() && tail.NextAfterPosition == 0 &&
            tail.SnapshotUtc == page.SnapshotUtc && tail.SnapshotMaxPosition == page.SnapshotMaxPosition,
            "changed live status excluded and post-cutoff enqueue excluded");
        var rejected = request.Clone(); rejected.Statuses.Add(ExchangeStatus.Rejected);
        Check((await Page(rejected)).Entries.Single().Id == fourth.ToString(), "explicit rejected filter");

        var beforeExport = await Fingerprint();
        var outdir = Directory.CreateTempSubdirectory("retail-exchange-queue-csv-");
        try
        {
            var csv = Path.Combine(outdir.FullName, "queue.csv");
            var child = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { office, "exchange-queue", address.ToString(), date, date, csv }) child.ArgumentList.Add(arg);
            child.Environment.Clear();
            foreach (var name in new[] { "DOTNET_ROOT", "HOME", "PATH" })
                if (Environment.GetEnvironmentVariable(name) is { } value) child.Environment[name] = value;
            child.Environment["RetailExchange__Token"] = admin.Token;
            using var running = Process.Start(child) ?? throw new InvalidOperationException("Cannot test queue CSV exporter.");
            var stdout = running.StandardOutput.ReadToEndAsync(ct);
            var stderr = running.StandardError.ReadToEndAsync(ct);
            await running.WaitForExitAsync(ct);
            Check(running.ExitCode == 0 && File.Exists(csv), "production export completed");
            var text = await File.ReadAllTextAsync(csv, ct);
            Check(text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length == 4 &&
                text.Contains(first.ToString()) && text.Contains(third.ToString()) && text.Contains(late.ToString()) &&
                !text.Contains(second.ToString()) && !text.Contains(secret) &&
                !(await stdout).Contains(secret) && !(await stderr).Contains(secret), "CSV is bounded and secret-free");
        }
        finally { outdir.Delete(true); }
        Check(await Fingerprint() == beforeExport, "bearer-token export did not write any server state");
        Console.WriteLine("Exchange queue lab passed: roles, exact filters, live status/cutoff keyset, redaction, actual CSV and unchanged database.");

        Task<ListIntegrationOperationsReply> Page(ListIntegrationOperationsRequest body) =>
            api.ListOperationsAsync(body, cancellationToken: ct).ResponseAsync;

        async Task Refused(IntegrationExchange.IntegrationExchangeClient client, ListIntegrationOperationsRequest body, StatusCode expected)
        {
            try { await client.ListOperationsAsync(body, cancellationToken: ct); }
            catch (RpcException ex) when (ex.StatusCode == expected) { return; }
            throw new InvalidOperationException("Queue call did not reject with expected status: " + expected);
        }

        Task<string?> Fingerprint() => Scalar("""
            SELECT md5(concat(
                (SELECT string_agg(row_to_json(e)::text, ',' ORDER BY id) FROM integration_exchange e),
                (SELECT string_agg(row_to_json(h)::text, ',' ORDER BY position) FROM integration_exchange_history h),
                (SELECT count(*) FROM audit_entry), (SELECT count(*) FROM access_session)))
            """);

        async Task<Guid> Seed(string adapter, string operation, int status, string day, string code)
        {
            var rule = Guid.NewGuid();
            var id = Guid.NewGuid();
            var dayValue = DateOnly.ParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var privateBytes = System.Text.Encoding.UTF8.GetBytes(secret);
            await Query("""
                INSERT INTO integration_rule(id,adapter,operation,effective_from,enabled,configuration,secret_reference)
                VALUES ($1,$2,$3,$4,true,$5,$6) ON CONFLICT(adapter,operation,effective_from) DO NOTHING
                """, rule, adapter, operation, dayValue, privateBytes, secret);
            await Query("""
                INSERT INTO integration_exchange(id,rule_id,adapter,operation,business_date,requested_by,request,status,
                    code,result,lease_id,attempts)
                VALUES ($1,(SELECT id FROM integration_rule WHERE adapter=$2 AND operation=$3 AND effective_from=$4),
                    $2,$3,$4,$5,$6,$7,$8,$6,CASE WHEN $7=2 THEN $9 ELSE NULL END,1)
                """, id, adapter, operation, dayValue, Guid.Parse(user.Id), privateBytes, status, code, Guid.NewGuid());
            await Query("INSERT INTO integration_exchange_history(exchange_id,attempt,status,code) VALUES ($1,0,1,'queued')", id);
            return id;
        }

        async Task Query(string sql, params object[] args)
        {
            await using var command = new NpgsqlCommand(sql, db);
            foreach (var arg in args) command.Parameters.Add(new NpgsqlParameter { Value = arg });
            await command.ExecuteNonQueryAsync(ct);
        }

        async Task<string?> Scalar(string sql)
        {
            await using var command = new NpgsqlCommand(sql, db);
            return (string?)await command.ExecuteScalarAsync(ct);
        }
    }

    private static void Check(bool success, string context)
    {
        if (!success) throw new InvalidOperationException("Exchange queue fixture: " + context);
    }
}

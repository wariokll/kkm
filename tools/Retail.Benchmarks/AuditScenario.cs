using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Audit.V1;
using Retail.Inventory.V1;
using Retail.Prototype.V1;

internal static class AuditScenario
{
    public static async Task RunAsync(Uri address)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var audit = new AuditJournal.AuditJournalClient(admin);
        var stock = new Stock.StockClient(admin);
        var journal = new EventJournal.EventJournalClient(admin);
        var accounts = new Accounts.AccountsClient(admin);
        var start = await audit.VerifyChainAsync(new VerifyChainRequest(), cancellationToken: token);
        Require(start.Valid, "existing chain");

        var warehouse = Reference("Audit warehouse");
        var product = Reference("Audit product");
        await stock.AddWarehouseAsync(warehouse, cancellationToken: token);
        await stock.AddWarehouseAsync(warehouse, cancellationToken: token);
        await stock.AddProductAsync(product, cancellationToken: token);
        var receipt = new PostReceiptRequest
        {
            DocumentId = NewId(), WarehouseId = warehouse.Id,
            Lines = { new ReceiptLine { ProductId = product.Id, QuantityMilli = 2000 } }
        };
        var submissions = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => stock.PostReceiptAsync(receipt, cancellationToken: token).ResponseAsync));
        Require(submissions.Count(item => !item.Duplicate) == 1, "one successful receipt");

        var rejected = new PostSaleRequest
        {
            DocumentId = NewId(), WarehouseId = warehouse.Id,
            Lines = { new SaleLine { ProductId = product.Id, QuantityMilli = 3000 } }
        };
        await ExpectErrorAsync(stock.PostSaleAsync(rejected, cancellationToken: token).ResponseAsync,
            StatusCode.FailedPrecondition);

        var @event = new AppendEventRequest
        {
            EventId = NewId(), EventType = "audit_test", Payload = ByteString.CopyFromUtf8("event")
        };
        await journal.AppendAsync(@event, cancellationToken: token);
        await journal.AppendAsync(@event, cancellationToken: token);
        var changed = @event.Clone();
        changed.Payload = ByteString.CopyFromUtf8("conflicting payload");
        await ExpectErrorAsync(journal.AppendAsync(changed, cancellationToken: token).ResponseAsync,
            StatusCode.AlreadyExists);

        var login = "audit-" + Guid.NewGuid().ToString("N")[..12];
        var password = Guid.NewGuid().ToString("N");
        var user = await accounts.CreateUserAsync(new CreateUserRequest
        {
            Login = login, Password = password, Roles = { "cashier" }
        }, cancellationToken: token);
        var session = await BenchmarkAccess.LoginAsync(channel, address, login, password, token);
        var cashier = BenchmarkAccess.Authorized(channel, session);
        await ExpectErrorAsync(new AuditJournal.AuditJournalClient(cashier).ListEntriesAsync(new ListEntriesRequest(),
            cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        await ExpectErrorAsync(new AuditJournal.AuditJournalClient(channel).VerifyChainAsync(new VerifyChainRequest(),
            cancellationToken: token).ResponseAsync, StatusCode.Unauthenticated);
        await new Accounts.AccountsClient(cashier).LogoutAsync(new LogoutRequest(), cancellationToken: token);

        var expected = new (string Action, string Subject)[]
        {
            ("inventory.warehouse_added", warehouse.Id),
            ("inventory.product_added", product.Id),
            ("inventory.receipt_posted", receipt.DocumentId),
            ("event.appended", @event.EventId),
            ("access.user_created", user.Id),
            ("access.login", user.Id),
            ("access.logout", user.Id)
        };
        long cursor = start.CheckedEntries;
        ByteString? previous = null;
        for (var index = 0; index < expected.Length; index++)
        {
            var page = await audit.ListEntriesAsync(new ListEntriesRequest { AfterPosition = cursor, PageSize = 1 },
                cancellationToken: token);
            var entry = page.Entries.Single();
            Require(entry.Position == cursor + 1 && (entry.Action, entry.SubjectId) == expected[index],
                "expected audit entry at " + entry.Position);
            Require(page.HasMore == (index < expected.Length - 1), "page continuation");
            Require(Guid.TryParse(entry.ActorId, out _) && entry.Hash.Length == 32 && entry.PreviousHash.Length == 32,
                "actor identity and hashes");
            if (index >= 5)
            {
                Require(entry.ActorId == user.Id, "cashier session actor");
            }

            Require(previous is null || entry.PreviousHash.Equals(previous), "link across pages");
            cursor = entry.Position;
            previous = entry.Hash;
        }

        var end = await audit.VerifyChainAsync(new VerifyChainRequest(), cancellationToken: token);
        Require(end.Valid && end.CheckedEntries == cursor, "complete chain after operations");
        Console.WriteLine("Audit checks passed: actor attribution, transactional entries, retries, pagination and access.");
    }

    public static async Task<bool> VerifyAsync(Uri address)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, limit.Token);
        var result = await new AuditJournal.AuditJournalClient(admin).VerifyChainAsync(new VerifyChainRequest(),
            cancellationToken: limit.Token);
        Console.WriteLine(result.Valid
            ? $"Verified {result.CheckedEntries} audit entries."
            : $"Audit chain diverges at position {result.FirstInvalidPosition}, checked {result.CheckedEntries} entries.");
        return result.Valid;
    }

    private static AddReferenceRequest Reference(string name) =>
        new() { Id = NewId(), Name = name, SourceSystem = "audit_test", SourceId = NewId() };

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
            throw new InvalidOperationException($"Audit check failed: {scenario}.");
        }
    }
}

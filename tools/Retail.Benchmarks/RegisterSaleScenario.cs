using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Audit.V1;
using Retail.Inventory.V1;
using Retail.Prototype.V1;
using Retail.Register;
using Retail.Sync;

internal static class RegisterSaleScenario
{
    public static async Task RunAsync(Uri address, bool expectLegacyAgeAudit = false)
    {
        if (expectLegacyAgeAudit && !address.IsLoopback)
        {
            throw new ArgumentException("The legacy age-audit comparison is for an isolated loopback server only.", nameof(address));
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var accounts = new Accounts.AccountsClient(admin);
        var audit = new AuditJournal.AuditJournalClient(admin);
        var journal = new EventJournal.EventJournalClient(admin);
        var stock = new Stock.StockClient(admin);
        var password = Guid.NewGuid().ToString("N");
        var first = await CreateUserAsync("cashier");
        var second = await CreateUserAsync("cashier");
        var clerk = await CreateUserAsync("stock_clerk");
        using var cashier = await SignInAsync(first);
        using var otherCashier = await SignInAsync(second);
        using var clerkSession = await SignInAsync(clerk);
        var warehouse = Reference("Register sales warehouse");
        var product = Reference("Register sales product");
        var otherProduct = Reference("Register sales second product");
        await stock.AddWarehouseAsync(warehouse, cancellationToken: token);
        await stock.AddProductAsync(product, cancellationToken: token);
        await stock.AddProductAsync(otherProduct, cancellationToken: token);
        await stock.PostReceiptAsync(Receipt(product.Id, 3000), cancellationToken: token);
        var newer = Receipt(product.Id, 6000);
        await stock.PostReceiptAsync(newer, cancellationToken: token);

        var terminal = NewId();
        var sale = Sale(4000);
        await ExpectErrorAsync(new Stock.StockClient(channel).SubmitRegisterSaleAsync(sale, cancellationToken: token)
            .ResponseAsync, StatusCode.Unauthenticated);
        await ExpectErrorAsync(clerkSession.SubmitSaleAsync(sale, token), StatusCode.PermissionDenied);
        var auditStart = await audit.VerifyChainAsync(new VerifyChainRequest(), cancellationToken: token);
        Require(auditStart.Valid, "valid chain before sale");
        var attempts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => cashier.SubmitSaleAsync(sale, token)));
        var original = attempts.Single(reply => !reply.Duplicate);
        Require(original.JournalSequence > 0 && attempts.All(reply => reply.DocumentId == sale.ReceiptId
            && reply.JournalSequence == original.JournalSequence), "one journal position and document");
        var document = await GetDocumentAsync(sale).ConfigureAwait(false);
        Require(document.Kind == InventoryDocumentKind.Sale && document.Status == InventoryDocumentStatus.Posted,
            "posted sale in the stock API");
        var balance = await stock.GetBalanceAsync(new GetBalanceRequest
        {
            ProductId = product.Id, WarehouseId = warehouse.Id
        }, cancellationToken: token);
        Require(balance.QuantityMilli == 5000 && balance.Lots.Single().ReceiptDocumentId == newer.DocumentId,
            "one deduction from the oldest lots");
        var snapshot = await stock.SyncStockAsync(new SyncStockRequest { WarehouseId = warehouse.Id },
            cancellationToken: token);
        Require(snapshot.Items.Single().QuantityMilli == 5000, "server sync publishes the new quantity");

        await cashier.SignOutAsync(token);
        using var resumed = await SignInAsync(first);
        var retry = await resumed.SubmitSaleAsync(sale, token);
        Require(retry.Duplicate && retry.JournalSequence == original.JournalSequence && retry.DocumentId == sale.ReceiptId,
            "replay across cashier sessions");
        var changed = sale.Clone();
        changed.Lines[0].QuantityMilli++;
        await ExpectErrorAsync(resumed.SubmitSaleAsync(changed, token), StatusCode.AlreadyExists);
        await ExpectErrorAsync(otherCashier.SubmitSaleAsync(sale, token), StatusCode.PermissionDenied);
        var reserved = new AppendEventRequest
        {
            EventId = NewId(), EventType = "register.sale.v1", Payload = ByteString.Empty
        };
        await ExpectErrorAsync(journal.AppendAsync(reserved, cancellationToken: token).ResponseAsync,
            StatusCode.InvalidArgument);
        var collision = Sale(1000);
        await journal.AppendAsync(new AppendEventRequest
        {
            EventId = collision.ReceiptId, EventType = "acceptance.opaque"
        }, cancellationToken: token);
        await ExpectErrorAsync(resumed.SubmitSaleAsync(collision, token), StatusCode.AlreadyExists);
        await ExpectErrorAsync(GetDocumentAsync(collision), StatusCode.NotFound);

        var shortSale = Sale(1000);
        shortSale.Lines.Add(new SaleLine { ProductId = otherProduct.Id, QuantityMilli = 2000 });
        await ExpectErrorAsync(resumed.SubmitSaleAsync(shortSale, token), StatusCode.FailedPrecondition);
        await ExpectErrorAsync(GetDocumentAsync(shortSale), StatusCode.NotFound);
        var unchanged = await stock.SyncStockAsync(new SyncStockRequest { WarehouseId = warehouse.Id },
            cancellationToken: token);
        Require(unchanged.Equals(snapshot), "failed submissions and retries leave stock and cursor unchanged");
        var activity = await audit.ListEntriesAsync(new ListEntriesRequest
        {
            AfterPosition = auditStart.CheckedEntries, PageSize = 100
        }, cancellationToken: token);
        var saleEntries = activity.Entries.Where(entry => entry.SubjectId == sale.ReceiptId).ToArray();
        Require(!activity.HasMore && saleEntries.Select(entry => entry.Action)
            .SequenceEqual(new[] { "inventory.sale_posted", "event.appended" })
            && saleEntries.All(entry => entry.ActorId == first.Id)
            && activity.Entries.All(entry => entry.SubjectId != shortSale.ReceiptId),
            "one audit pair attributed to the cashier and no entries for failed posting");

        await stock.PostReceiptAsync(Receipt(otherProduct.Id, 2000), cancellationToken: token);
        var accepted = await resumed.SubmitSaleAsync(shortSale, token);
        Require(!accepted.Duplicate && accepted.JournalSequence > original.JournalSequence,
            "failed sale can be submitted after replenishment");
        var delta = await stock.SyncStockAsync(new SyncStockRequest
        {
            WarehouseId = warehouse.Id, CacheEpoch = snapshot.CacheEpoch, AfterRevision = snapshot.NextRevision
        }, cancellationToken: token);
        Require(delta.Items.Count == 2 && delta.Items.Single(item => item.ProductId == product.Id).QuantityMilli == 4000
            && delta.Items.Single(item => item.ProductId == otherProduct.Id).QuantityMilli == 0,
            "multiline sale and zero balance in the delta");
        await stock.ReverseDocumentAsync(new ReverseDocumentRequest
        {
            DocumentId = NewId(), ReversesDocumentId = shortSale.ReceiptId
        }, cancellationToken: token);
        Require((await resumed.SubmitSaleAsync(shortSale, token)).Duplicate, "receipt remains acknowledged after reversal");
        var reversed = await GetDocumentAsync(shortSale);
        Require(reversed.Status == InventoryDocumentStatus.Reversed, "replay preserves the reversed status");
        await VerifyRelayedReceiptAsync();
        await resumed.SignOutAsync(token);
        await otherCashier.SignOutAsync(token);
        await clerkSession.SignOutAsync(token);
        Require((await audit.VerifyChainAsync(new VerifyChainRequest(), cancellationToken: token)).Valid,
            "valid chain after sale and reversal");
        Console.WriteLine("Register sales passed: roles, concurrent retries, FIFO, audit, rollback, balance sync and reversal.");

        async Task<User> CreateUserAsync(string role) =>
            await accounts.CreateUserAsync(new CreateUserRequest
            {
                Login = "sales-" + Guid.NewGuid().ToString("N")[..16], Password = password, Roles = { role }
            }, cancellationToken: token);

        Task<RegisterSession> SignInAsync(User user) =>
            RegisterSession.SignInAsync(address.AbsoluteUri, user.Login, password, token);

        PostReceiptRequest Receipt(string productId, long quantity) => new()
        {
            DocumentId = NewId(), WarehouseId = warehouse.Id,
            Lines = { new ReceiptLine { ProductId = productId, QuantityMilli = quantity } }
        };

        SubmitRegisterSaleRequest Sale(long quantity) => new()
        {
            ReceiptId = NewId(), RegisterId = terminal, WarehouseId = warehouse.Id,
            Lines = { new SaleLine { ProductId = product.Id, QuantityMilli = quantity } }
        };

        Task<InventoryDocument> GetDocumentAsync(SubmitRegisterSaleRequest receipt) =>
            stock.GetDocumentAsync(new GetDocumentRequest { DocumentId = receipt.ReceiptId },
                cancellationToken: token).ResponseAsync;

        async Task VerifyRelayedReceiptAsync()
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var publicKey = ByteString.CopyFrom(key.ExportSubjectPublicKeyInfo());
            var access = new Accounts.AccountsClient(channel);
            await ExpectErrorAsync(LoginRaw(first, terminal, ByteString.CopyFromUtf8("invalid key")), StatusCode.InvalidArgument);
            var author = await LoginRaw(first, terminal, publicKey);
            var sender = await LoginRaw(second, terminal, publicKey);
            var wrongRegister = await LoginRaw(second, NewId(), ByteString.Empty);
            var keyId = Guid.Parse(author.OfflineTicket.ReceiptKeyId);
            var receipt = Sale(1000);
            receipt.AgeEvidence = new RegisterAgeEvidence
            {
                AttemptId = NewId(),
                CheckedAtUnixMs = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds(),
                Method = RegisterAgeMethod.Document
            };
            var signed = Sign(receipt);
            var baseline = await audit.VerifyChainAsync(new VerifyChainRequest(), cancellationToken: token);
            var startBalance = await stock.GetBalanceAsync(new GetBalanceRequest
            {
                ProductId = product.Id, WarehouseId = warehouse.Id
            }, cancellationToken: token);

            var invalid = receipt.Clone();
            invalid.Lines[0].QuantityMilli = 2000;
            await ExpectErrorAsync(Submit(invalid, sender, keyId.ToString(), signed), StatusCode.PermissionDenied);
            await ExpectErrorAsync(Submit(receipt, sender, sender.OfflineTicket.ReceiptKeyId, signed), StatusCode.PermissionDenied);
            await ExpectErrorAsync(Submit(receipt, wrongRegister, keyId.ToString(), signed), StatusCode.PermissionDenied);
            await ExpectErrorAsync(GetDocumentAsync(receipt), StatusCode.NotFound);

            if (!expectLegacyAgeAudit)
            {
                var invalidAge = receipt.Clone();
                invalidAge.AgeEvidence.Method = RegisterAgeMethod.Unspecified;
                await ExpectErrorAsync(Submit(invalidAge, sender, keyId.ToString(), Sign(invalidAge)), StatusCode.InvalidArgument);
            }
            var changedEvidence = receipt.Clone();
            changedEvidence.AgeEvidence.AttemptId = NewId();
            await ExpectErrorAsync(Submit(changedEvidence, sender, keyId.ToString(), signed), StatusCode.PermissionDenied);

            var actorClient = new Accounts.AccountsClient(BenchmarkAccess.Authorized(channel, author));
            await actorClient.LogoutAsync(new LogoutRequest(), cancellationToken: token);
            var submitted = await Task.WhenAll(Enumerable.Range(0, 4)
                .Select(_ => Submit(receipt, sender, keyId.ToString(), signed)));
            var stored = submitted.Single(reply => !reply.Duplicate);
            var requestChecksum = SHA256.HashData(receipt.ToByteArray());
            Require(submitted.All(reply => reply.DocumentId == receipt.ReceiptId
                && reply.JournalSequence == stored.JournalSequence
                && reply.ChecksumSha256.Equals(SyncChecksum.ReceiptAcknowledgement(requestChecksum, reply))),
                "relayed receipt commits exactly once and all acknowledgement checksums match");
            Require((await GetDocumentAsync(receipt)).Status == InventoryDocumentStatus.Posted, "relayed receipt posts a document");
            var after = await stock.GetBalanceAsync(new GetBalanceRequest
            {
                ProductId = product.Id, WarehouseId = warehouse.Id
            }, cancellationToken: token);
            Require(startBalance.QuantityMilli - after.QuantityMilli == 1000, "relayed receipt adjusts stock once");

            await ExpectErrorAsync(Submit(changedEvidence, sender, keyId.ToString(), Sign(changedEvidence)), StatusCode.AlreadyExists);

            await accounts.SetUserRolesAsync(new SetUserRolesRequest
            {
                UserId = first.Id, Roles = { "stock_clerk" }, ExpectedRoles = { "cashier" }
            }, cancellationToken: token);
            var revoked = Sale(1000);
            await ExpectErrorAsync(Submit(revoked, sender, keyId.ToString(), Sign(revoked)), StatusCode.PermissionDenied);
            await ExpectErrorAsync(GetDocumentAsync(revoked), StatusCode.NotFound);
            var entries = await audit.ListEntriesAsync(new ListEntriesRequest
            {
                AfterPosition = baseline.CheckedEntries, PageSize = 100
            }, cancellationToken: token);
            var posting = entries.Entries.Where(entry => entry.SubjectId == receipt.ReceiptId).ToArray();
            string[] postingActions = expectLegacyAgeAudit
                ? ["inventory.sale_posted", "event.appended"]
                : ["register.sale.age_verified", "inventory.sale_posted", "event.appended"];
            Require(posting.Select(entry => entry.Action).SequenceEqual(postingActions)
                && posting.All(entry => entry.ActorId == first.Id)
                && entries.Entries.All(entry => entry.SubjectId != revoked.ReceiptId),
                "relayed sale belongs to its original cashier and has the expected audit capabilities");
            Console.WriteLine("Receipt relay passed: original actor after logout, one posting, changed payload, wrong key and register, revoked role.");
            if (expectLegacyAgeAudit)
            {
                Console.WriteLine("Legacy audit limit confirmed: signed receipt posted once, but no server-side age-verification event was recorded.");
            }

            Task<Session> LoginRaw(User actor, string register, ByteString proofPublicKey) =>
                access.LoginAsync(new LoginRequest
                {
                    Login = actor.Login, Password = password, RegisterId = register, RegisterReceiptPublicKey = proofPublicKey
                }, cancellationToken: token).ResponseAsync;

            byte[] Sign(SubmitRegisterSaleRequest request) =>
                key.SignHash(RegisterReceiptSignature.Digest(keyId, isReturn: false, request.ToByteArray()),
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

            Task<SubmitRegisterSaleReply> Submit(SubmitRegisterSaleRequest request, Session sendingSession, string verificationKey,
                byte[] signature) =>
                new Stock.StockClient(channel).SubmitRegisterSaleAsync(request, new Metadata
                {
                    { "authorization", "Bearer " + sendingSession.Token },
                    { SyncChecksum.ReceiptHeader, SHA256.HashData(request.ToByteArray()) },
                    { RegisterReceiptSignature.KeyHeader, verificationKey },
                    { RegisterReceiptSignature.SignatureHeader, signature }
                }, cancellationToken: token).ResponseAsync;
        }
    }

    private static AddReferenceRequest Reference(string name) =>
        new() { Id = NewId(), Name = name, SourceSystem = "register_sales_test", SourceId = NewId() };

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
            throw new InvalidOperationException($"Register sale check failed: {scenario}.");
        }
    }
}

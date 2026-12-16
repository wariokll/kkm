using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Retail.Access.V1;
using Retail.Integrations.V1;
using Retail.Inventory.V1;
using Retail.Marking.V1;
using Retail.Register;

internal static class MarkingWriteOffScenario
{
    private const string Inn = "7700000000";
    private const string RuleSecret = "gis_mt_fixture";
    private const string ApiToken = "gis-mt-fixture-only";

    public static async Task RunAsync(Uri address, int port)
    {
        using var limit = ScenarioBudget.Start(45);
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var stock = new Stock.StockClient(admin);
        var exchange = new IntegrationExchange.IntegrationExchangeClient(admin);
        var administrator = new Marking.MarkingClient(admin);
        var date = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        try
        {
            await exchange.ResolveRuleAsync(new ResolveIntegrationRuleRequest
            {
                Adapter = "gis-mt", Operation = "write-off", BusinessDate = date
            }, cancellationToken: token);
        }
        catch (RpcException problem) when (problem.StatusCode == StatusCode.NotFound)
        {
            await exchange.PublishRuleAsync(new IntegrationRule
            {
                Id = Id(), Adapter = "gis-mt", Operation = "write-off", EffectiveFrom = date, Enabled = true, SecretReference = RuleSecret
            }, cancellationToken: token);
        }

        var clerk = await Employee("stock_clerk");
        var observer = await Employee("stock_clerk");
        var cashier = await Employee("cashier");
        var unit = await stock.AddMeasurementUnitAsync(new AddMeasurementUnitRequest
        {
            Id = Id(), Name = "GIS MT fixture unit", Symbol = "шт.", SourceSystem = "gis_mt_fixture", SourceId = Id()
        }, cancellationToken: token);
        var warehouse = Reference("GIS MT fixture warehouse");
        var destination = Reference("GIS MT fixture destination");
        await stock.AddWarehouseAsync(warehouse, cancellationToken: token);
        await stock.AddWarehouseAsync(destination, cancellationToken: token);
        var product = Reference("GIS MT fixture milk");
        product.Barcode = DemoCatalog.BarcodeFor(RandomNumberGenerator.GetInt32(1, 1_000_000_000));
        await stock.AddProductAsync(product, cancellationToken: token);
        await stock.ConfigureProductAsync(new ConfigureProductRequest
        {
            ProductId = product.Id, MarkingGroupId = 8,
            Profile = new ProductProfile { UnitId = unit.Id, QuantityKind = ProductQuantityKind.Piece }
        }, cancellationToken: token);
        await Receive(100);
        await Receive(200);
        var lots = (await Balance()).Lots;
        var firstLot = lots.Single(lot => lot.UnitCostKopecks == 100).LotId;
        var secondLot = lots.Single(lot => lot.UnitCostKopecks == 200).LotId;
        var gtin = product.Barcode.PadLeft(14, '0');
        var fixture = new Fixture();
        await using var host = fixture.CreateHost(port);
        await host.StartAsync(token);

        var first = Draft("accepted", firstLot);
        await ExpectError(async () => await cashier.PrepareWriteOffAsync(first, cancellationToken: token), StatusCode.PermissionDenied);
        await ExpectError(async () => await exchange.EnqueueAsync(new EnqueueIntegrationRequest
        {
            Id = Id(), Adapter = "gis-mt", Operation = "write-off", BusinessDate = date
        }, cancellationToken: token), StatusCode.FailedPrecondition);
        var signed = await Signed(first);
        var changed = signed.Clone();
        changed.WriteOff.Packages[0].DataMatrix = PiotEmulator.Scan(gtin, "changed");
        await ExpectError(async () => await clerk.SubmitWriteOffAsync(changed, cancellationToken: token), StatusCode.FailedPrecondition);
        var wrongGtin = Draft("wrong", firstLot);
        wrongGtin.Packages[0].DataMatrix = PiotEmulator.Scan(DemoCatalog.BarcodeFor(0).PadLeft(14, '0'), "wrong");
        var signedWrong = await Signed(wrongGtin);
        await ExpectError(async () => await clerk.SubmitWriteOffAsync(signedWrong, cancellationToken: token), StatusCode.InvalidArgument);
        var duplicates = first.Clone();
        duplicates.Packages.Add(new MarkingWriteOffPackage
        {
            LotId = secondLot, DataMatrix = first.Packages[0].DataMatrix.Replace("93TEST", "93EDIT", StringComparison.Ordinal)
        });
        await ExpectError(async () => await clerk.PrepareWriteOffAsync(duplicates, cancellationToken: token), StatusCode.InvalidArgument);

        var replays = await Task.WhenAll(clerk.SubmitWriteOffAsync(signed, cancellationToken: token).ResponseAsync,
            clerk.SubmitWriteOffAsync(signed, cancellationToken: token).ResponseAsync);
        Require(replays.Count(reply => !reply.Duplicate) == 1, "an exact concurrent repeat enqueues only one operation");
        await fixture.Created.Task.WaitAsync(token);
        Require((await Status(first.Id)).State == MarkingWriteOffState.Pending && (await Balance()).QuantityMilli == 2000,
            "acceptance of the creation request does not yet spend the lot");
        var expiryView = StockExpiryScenario.Request(warehouse.Id, product.Id, date);
        Require(StockExpiryScenario.Free(await stock.GetStockExpiryAsync(expiryView, cancellationToken: token)) == 1000,
            "expiry view subtracts GIS MT write-off hold from otherwise unchanged stock");
        await ExpectError(async () => await observer.GetWriteOffAsync(new GetMarkingWriteOffRequest { Id = first.Id }, cancellationToken: token),
            StatusCode.PermissionDenied);
        await ExpectError(async () => await stock.PostWriteOffAsync(new PostWriteOffRequest
        {
            DocumentId = Id(), WarehouseId = warehouse.Id, Reason = "bypass",
            Lines = { new StockMovementLine { ProductId = product.Id, LotId = secondLot, QuantityMilli = 1000 } }
        }, cancellationToken: token), StatusCode.FailedPrecondition);
        await ExpectError(async () => await stock.PostTransferAsync(Transfer(firstLot), cancellationToken: token), StatusCode.FailedPrecondition);
        var sameCode = await Signed(Draft("accepted", secondLot));
        await ExpectError(async () => await clerk.SubmitWriteOffAsync(sameCode, cancellationToken: token), StatusCode.FailedPrecondition);

        fixture.AllowConfirmation = true;
        var posted = await Wait(first.Id, MarkingWriteOffState.Posted);
        Require(Guid.TryParse(posted.ExternalDocumentId, out _) && fixture.Creates == 1
            && (await Balance()).Lots.Single() is { UnitCostKopecks: 200, QuantityMilli: 1000 },
            "only the selected first lot was debited on the correlated GIS MT confirmation");
        Require((await clerk.SubmitWriteOffAsync(signed, cancellationToken: token)).Duplicate && (await Balance()).QuantityMilli == 1000,
            "a repeated signed request returns the posted result without shipping or debiting again");
        await ExpectError(async () => await stock.ReverseDocumentAsync(new ReverseDocumentRequest
        {
            DocumentId = Id(), ReversesDocumentId = first.Id
        }, cancellationToken: token), StatusCode.FailedPrecondition);

        var rejected = Draft("rejected", secondLot);
        await clerk.SubmitWriteOffAsync(await Signed(rejected), cancellationToken: token);
        var refused = await Wait(rejected.Id, MarkingWriteOffState.Rejected);
        Require((await Balance()).QuantityMilli == 1000, "GIS MT refusal keeps stock intact");
        Require(StockExpiryScenario.Free(await stock.GetStockExpiryAsync(expiryView, cancellationToken: token)) == 1000,
            "rejected write-off releases the expiry view quantity");

        // The rejected code can be reserved again. The fixture drops the response to the next POST.
        fixture.DropCreationReply = true;
        var uncertain = Draft("rejected", secondLot);
        await clerk.SubmitWriteOffAsync(await Signed(uncertain), cancellationToken: token);
        var needsReview = await Wait(uncertain.Id, MarkingWriteOffState.NeedsReview);
        Require(needsReview.Code == "gis-mt-creation-uncertain" && needsReview.ExternalDocumentId.Length == 0 && fixture.Creates == 3,
            "lost creation reply is held for review without a second POST");
        await ExpectError(async () => await stock.PostTransferAsync(Transfer(secondLot), cancellationToken: token),
            StatusCode.FailedPrecondition);
        Require((await Balance()).QuantityMilli == 1000, "uncertain outcome preserves the quantity and the reservation");

        using var session = await RegisterSession.SignInAsync(address.AbsoluteUri, Environment.GetEnvironmentVariable("RetailAdmin__Login")!,
            Environment.GetEnvironmentVariable("RetailAdmin__Password")!, token);
        var directory = Directory.CreateTempSubdirectory("retail-gis-mt-writeoff-");
        try
        {
            var cache = new StockCache(Path.Combine(directory.FullName, "stock.db"));
            await session.SyncAsync(cache, warehouse.Id, token);
            Require(cache.Find(session.Origin, warehouse.Id, product.Barcode).Single().QuantityMilli == 1000,
                "register sync exposes the same posted quantity for the selected warehouse");

            var wrongDocument = new ReconcileMarkingWriteOffRequest { Id = uncertain.Id, ExternalDocumentId = refused.ExternalDocumentId };
            await ExpectError(async () => await clerk.ReconcileWriteOffAsync(wrongDocument, cancellationToken: token),
                StatusCode.PermissionDenied);
            await ExpectError(async () => await administrator.ReconcileWriteOffAsync(wrongDocument, cancellationToken: token),
                StatusCode.FailedPrecondition);
            var reconciliation = new ReconcileMarkingWriteOffRequest
            {
                Id = uncertain.Id, ExternalDocumentId = fixture.ExternalId(Guid.Parse(uncertain.Id)).ToString()
            };
            var recovered = await administrator.ReconcileWriteOffAsync(reconciliation, cancellationToken: token);
            Require(recovered.State == MarkingWriteOffState.Posted && recovered.ExternalDocumentId == reconciliation.ExternalDocumentId
                && (await administrator.ReconcileWriteOffAsync(reconciliation, cancellationToken: token)).Equals(recovered),
                "reconciliation checks the exact original document and returns the same committed result on retry");
            var operation = await exchange.GetOperationAsync(new GetIntegrationOperationRequest { Id = uncertain.Id }, cancellationToken: token);
            Require(operation.Status == ExchangeStatus.Succeeded && fixture.Creates == 3 && (await Balance()).QuantityMilli == 0,
                "reconciliation finalizes the operational journal and debits once without resending the write-off");
            await session.SyncAsync(cache, warehouse.Id, token);
            Require(cache.Find(session.Origin, warehouse.Id, product.Barcode).Single().QuantityMilli == 0,
                "register deltas replace the prior quantity with zero");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }

        fixture.DropCreationReply = false;
        var water = Reference("GIS MT fixture water");
        water.Barcode = DemoCatalog.BarcodeFor(RandomNumberGenerator.GetInt32(1, 1_000_000_000));
        await stock.AddProductAsync(water, cancellationToken: token);
        await stock.ConfigureProductAsync(new ConfigureProductRequest
        {
            ProductId = water.Id, MarkingGroupId = 13,
            Profile = new ProductProfile { UnitId = unit.Id, QuantityKind = ProductQuantityKind.Piece }
        }, cancellationToken: token);
        await stock.PostReceiptAsync(new PostReceiptRequest
        {
            DocumentId = Id(), WarehouseId = warehouse.Id,
            Lines = { new ReceiptLine { ProductId = water.Id, UnitCostKopecks = 100, QuantityMilli = 1000 } }
        }, cancellationToken: token);
        var waterBalance = new GetBalanceRequest { ProductId = water.Id, WarehouseId = warehouse.Id };
        var waterLot = (await stock.GetBalanceAsync(waterBalance, cancellationToken: token)).Lots.Single().LotId;
        var destruction = new PrepareMarkingWriteOffRequest
        {
            Id = Id(), WarehouseId = warehouse.Id, ProductGroup = 13, ActionDate = date, Reason = MarkingWriteOffReason.Destruction,
            Packages = { new MarkingWriteOffPackage
            {
                LotId = waterLot, DataMatrix = PiotEmulator.Scan(water.Barcode.PadLeft(14, '0'), "destroyed")
            } }
        };
        await clerk.SubmitWriteOffAsync(await Signed(destruction), cancellationToken: token);
        await Wait(destruction.Id, MarkingWriteOffState.Posted);
        Require((await stock.GetBalanceAsync(waterBalance, cancellationToken: token)).QuantityMilli == 0 && fixture.Creates == 4,
            "packaged water uses its own group and the destruction reason");
        Console.WriteLine("GIS MT write-off passed: milk, water, roles, exact lots and repeat, refusal, reconciliation and register sync.");

        Task<GetBalanceReply> Balance() => stock.GetBalanceAsync(new GetBalanceRequest
        {
            ProductId = product.Id, WarehouseId = warehouse.Id
        }, cancellationToken: token).ResponseAsync;

        Task Receive(long cost) => stock.PostReceiptAsync(new PostReceiptRequest
        {
            DocumentId = Id(), WarehouseId = warehouse.Id,
            Lines = { new ReceiptLine { ProductId = product.Id, UnitCostKopecks = cost, QuantityMilli = 1000 } }
        }, cancellationToken: token).ResponseAsync;

        PostTransferRequest Transfer(long lot) => new()
        {
            DocumentId = Id(), FromWarehouseId = warehouse.Id, ToWarehouseId = destination.Id,
            Lines = { new StockMovementLine { ProductId = product.Id, LotId = lot, QuantityMilli = 1000 } }
        };

        PrepareMarkingWriteOffRequest Draft(string serial, long lot) => new()
        {
            Id = Id(), WarehouseId = warehouse.Id, ProductGroup = 8, ActionDate = date, Reason = MarkingWriteOffReason.Expiration,
            Packages = { new MarkingWriteOffPackage { LotId = lot, DataMatrix = PiotEmulator.Scan(gtin, serial) } }
        };

        async Task<SubmitMarkingWriteOffRequest> Signed(PrepareMarkingWriteOffRequest draft)
        {
            var prepared = await clerk.PrepareWriteOffAsync(draft, cancellationToken: token);
            return new SubmitMarkingWriteOffRequest
            {
                WriteOff = draft, DocumentSha256 = prepared.DocumentSha256,
                DetachedSignature = ByteString.CopyFrom(SHA256.HashData(prepared.Document.Span))
            };
        }

        Task<MarkingWriteOffStatus> Status(string id) =>
            clerk.GetWriteOffAsync(new GetMarkingWriteOffRequest { Id = id }, cancellationToken: token).ResponseAsync;

        async Task<MarkingWriteOffStatus> Wait(string id, MarkingWriteOffState expected)
        {
            while (true)
            {
                var status = await Status(id);
                if (status.State != MarkingWriteOffState.Pending)
                {
                    Require(status.State == expected, $"expected {expected}, received {status.State} ({status.Code})");
                    return status;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(150), token);
            }
        }

        async Task<Marking.MarkingClient> Employee(string role)
        {
            var password = Id();
            var user = await new Accounts.AccountsClient(admin).CreateUserAsync(new CreateUserRequest
            {
                Login = $"mt-{Guid.NewGuid():N}"[..25], Password = password, Roles = { role }
            }, cancellationToken: token);
            return new Marking.MarkingClient(BenchmarkAccess.Authorized(channel,
                await BenchmarkAccess.LoginAsync(channel, address, user.Login, password, token)));
        }
    }

    private static AddReferenceRequest Reference(string name) => new() { Id = Id(), Name = name, SourceSystem = "gis_mt_fixture", SourceId = Id() };

    private static string Id() => Guid.CreateVersion7().ToString();

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static async Task ExpectError(Func<Task> action, StatusCode expected)
    {
        try
        {
            await action();
        }
        catch (RpcException problem) when (problem.StatusCode == expected)
        {
            return;
        }
        throw new InvalidOperationException($"Expected gRPC error {expected}.");
    }

    private sealed class Fixture
    {
        private readonly ConcurrentDictionary<Guid, (Guid LocalId, string Group, string Status, JsonElement Body)> _documents = new();
        private int _creates;
        public int Creates => Volatile.Read(ref _creates);
        public volatile bool AllowConfirmation;
        public volatile bool DropCreationReply;
        public TaskCompletionSource Created { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Guid ExternalId(Guid localId) => _documents.Single(item => item.Value.LocalId == localId).Key;

        public WebApplication CreateHost(int port)
        {
            var host = WebApplication.CreateSlimBuilder();
            host.Logging.ClearProviders();
            host.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, port));
            var app = host.Build();
            app.MapPost("/api/v3/true-api/lk/documents/create", (Func<HttpContext, Task<IResult>>)CreateAsync);
            app.MapGet("/api/v4/true-api/doc/list", (Func<HttpContext, IResult>)Status);
            app.MapGet("/api/v4/true-api/doc/{id:guid}/info", Info);
            return app;
        }

        private async Task<IResult> CreateAsync(HttpContext context)
        {
            var group = context.Request.Query["pg"].ToString();
            if (context.Request.Headers.Authorization != $"Bearer {ApiToken}" || group is not ("milk" or "water"))
            {
                return Results.Unauthorized();
            }
            var envelope = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: context.RequestAborted);
            var payload = envelope.GetProperty("product_document").GetBytesFromBase64();
            var signature = envelope.GetProperty("signature").GetBytesFromBase64();
            Require(envelope.GetProperty("document_format").GetString() == "MANUAL" && envelope.GetProperty("type").GetString() == "LK_RECEIPT"
                && signature.AsSpan().SequenceEqual(SHA256.HashData(payload)), "invalid True API signed envelope");
            using var json = JsonDocument.Parse(payload);
            var document = json.RootElement;
            Require(document.GetProperty("inn").GetString() == Inn
                && document.GetProperty("action").GetString() == (group == "milk" ? "EXPIRATION" : "DESTRUCTION"),
                "invalid withdrawal document");
            var local = Guid.Parse(document.GetProperty("document_number").GetString()!);
            var cis = document.GetProperty("products")[0].GetProperty("cis").GetString()!;
            Require(!cis.Contains('\u001d') && !cis.Contains("93TEST", StringComparison.Ordinal), "True API must receive the identification code");
            var external = Guid.NewGuid();
            var status = cis.EndsWith("rejected", StringComparison.Ordinal) && !DropCreationReply ? "CHECKED_NOT_OK" : "CHECKED_OK";
            _documents[external] = (local, group, status, document.Clone());
            Interlocked.Increment(ref _creates);
            Created.TrySetResult();
            if (DropCreationReply)
            {
                context.Abort();
            }
            return Results.Text(external.ToString(), "text/plain", Encoding.UTF8, StatusCodes.Status201Created);
        }

        private IResult Status(HttpContext context)
        {
            var query = context.Request.Query;
            if (context.Request.Headers.Authorization != $"Bearer {ApiToken}" || query["documentType"] != "LK_RECEIPT"
                || query["senderInn"] != Inn)
            {
                return Results.BadRequest();
            }
            if (!Guid.TryParse(query["number"], out var id) || !_documents.TryGetValue(id, out var document) || query["pg"] != document.Group)
            {
                return Results.NotFound();
            }
            return Results.Json(new
            {
                results = new[]
                {
                    new { number = id.ToString(), status = AllowConfirmation ? document.Status : "IN_PROGRESS", type = "LK_RECEIPT", senderInn = Inn, input = false }
                }
            });
        }

        private IResult Info(Guid id, HttpContext context) =>
            context.Request.Headers.Authorization == $"Bearer {ApiToken}" && context.Request.Query["body"] == "true"
                && _documents.TryGetValue(id, out var document) && context.Request.Query["pg"] == document.Group
                ? Results.Json(new[]
                {
                    new { number = id.ToString(), type = "LK_RECEIPT", senderInn = Inn, input = false, body = document.Body }
                })
                : Results.NotFound();
    }
}

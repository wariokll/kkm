using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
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

internal static class MarkingReceiptScenario
{
    private const string Participant = "7700000000";
    private const string SupplierInn = "7800000000";
    private const string Token = "gis-mt-fixture-only";

    public static async Task RunAsync(Uri address, int gisPort, int piotPort)
    {
        using var limit = ScenarioBudget.Start(50);
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var stock = new Stock.StockClient(admin);
        var commercial = new Commercial.CommercialClient(admin);
        var clerk = new Marking.MarkingClient(await Employee("stock_clerk"));
        var cashier = new Marking.MarkingClient(await Employee("cashier"));
        var unit = await stock.AddMeasurementUnitAsync(new AddMeasurementUnitRequest
        {
            Id = Id(), Name = "UTD fixture unit", Symbol = "шт.", SourceSystem = "gis_mt_receipt_fixture", SourceId = Id()
        }, cancellationToken: token);
        var warehouse = Reference("UTD fixture warehouse");
        var otherWarehouse = Reference("UTD fixture other warehouse");
        await stock.AddWarehouseAsync(warehouse, cancellationToken: token);
        await stock.AddWarehouseAsync(otherWarehouse, cancellationToken: token);
        var supplier = await Supplier(SupplierInn);
        var unrelatedSupplier = await Supplier("7900000000");
        var product = Reference("UTD fixture packaged water");
        product.Barcode = DemoCatalog.BarcodeFor(RandomNumberGenerator.GetInt32(1, 1_000_000_000));
        await stock.AddProductAsync(product, cancellationToken: token);
        await stock.ConfigureProductAsync(new ConfigureProductRequest
        {
            ProductId = product.Id, MarkingGroupId = 13,
            Profile = new ProductProfile { UnitId = unit.Id, QuantityKind = ProductQuantityKind.Piece }
        }, cancellationToken: token);

        var gtin = product.Barcode.PadLeft(14, '0');
        var first = PiotEmulator.Scan(gtin, "DIRECT1");
        var second = PiotEmulator.Scan(gtin, "LOCAL2");
        var fixture = new Fixture();
        await using var gis = fixture.CreateHost(gisPort);
        await gis.StartAsync(token);
        var piot = new PiotEmulator(new Dictionary<string, int> { [gtin] = 13 });
        await using var verifier = piot.CreateHost(piotPort);
        await verifier.StartAsync(token);

        var source = new ReadMarkingReceiptRequest { ExternalDocumentId = $"ON_SCHFDOP_{Id()}", ProductGroup = 13 };
        var request = new PostMarkingReceiptRequest
        {
            DocumentId = Id(), Source = source, WarehouseId = warehouse.Id, SupplierId = supplier,
            Lots = { Lot(1, first, 100), Lot(2, second, 200) }
        };
        var rows = new[]
        {
            new SourceProduct(first.Split('\u001d')[0], "EXEMPLARY", null, null, 1),
            new SourceProduct($"02{gtin}371", "OSU", gtin, "1", 2)
        };
        fixture.Set(source.ExternalDocumentId, "IN_PROGRESS", Participant, "1", rows);
        await ExpectError(async () => await clerk.PostIncomingReceiptAsync(request, cancellationToken: token), StatusCode.FailedPrecondition);
        fixture.Set(source.ExternalDocumentId, "CHECKED_OK", "9900000000", "1", rows);
        await ExpectError(async () => await clerk.ReadIncomingReceiptAsync(source, cancellationToken: token), StatusCode.FailedPrecondition);
        fixture.Set(source.ExternalDocumentId, "CHECKED_OK", Participant, "3", rows);
        await ExpectError(async () => await clerk.PostIncomingReceiptAsync(request, cancellationToken: token), StatusCode.FailedPrecondition);
        fixture.Set(source.ExternalDocumentId, "CHECKED_OK", Participant, "1", rows, productCount: 3);
        await ExpectError(async () => await clerk.ReadIncomingReceiptAsync(source, cancellationToken: token), StatusCode.FailedPrecondition);
        fixture.Set(source.ExternalDocumentId, "CHECKED_OK", Participant, "1", rows);
        await ExpectError(async () => await cashier.PostIncomingReceiptAsync(request, cancellationToken: token), StatusCode.PermissionDenied);
        var preview = await clerk.ReadIncomingReceiptAsync(source, cancellationToken: token);
        Require(preview.SupplierInn == SupplierInn && preview.Positions[0].Identities.Count == 1
            && preview.Positions[1].UnlistedPackages == 1, "the preview exposes the source identity and aggregate quantity");

        var incomplete = request.Clone();
        incomplete.Lots.RemoveAt(1);
        await ExpectError(async () => await clerk.PostIncomingReceiptAsync(incomplete, cancellationToken: token), StatusCode.FailedPrecondition);
        var wrongCode = request.Clone();
        wrongCode.Lots[0].DataMatrices[0] = PiotEmulator.Scan(gtin, "FOREIGN");
        await ExpectError(async () => await clerk.PostIncomingReceiptAsync(wrongCode, cancellationToken: token), StatusCode.FailedPrecondition);
        var wrongSupplier = request.Clone();
        wrongSupplier.SupplierId = unrelatedSupplier;
        await ExpectError(async () => await clerk.PostIncomingReceiptAsync(wrongSupplier, cancellationToken: token), StatusCode.FailedPrecondition);
        Require((await Balance()).QuantityMilli == 0, "invalid and incomplete receipts make no stock movements");

        var posted = await Task.WhenAll(clerk.PostIncomingReceiptAsync(request, cancellationToken: token).ResponseAsync,
            clerk.PostIncomingReceiptAsync(request, cancellationToken: token).ResponseAsync);
        Require(posted.Count(item => item.Duplicate) == 1, "two simultaneous requests post one receipt");
        var lots = (await Balance()).Lots;
        Require(lots.Count == 2 && lots.All(lot => lot.QuantityMilli == 1000 && lot.ReceiptDocumentId == request.DocumentId),
            "confirmed UTD posts two separately traceable lots");
        var early = lots.Single(lot => lot.UnitCostKopecks == 100).LotId;
        var late = lots.Single(lot => lot.UnitCostKopecks == 200).LotId;
        fixture.Available = false;
        Require((await clerk.PostIncomingReceiptAsync(request, cancellationToken: token)).Duplicate,
            "exact retry returns the posted receipt during a GIS MT outage");
        var repeated = request.Clone();
        repeated.DocumentId = Id();
        await ExpectError(async () => await clerk.PostIncomingReceiptAsync(repeated, cancellationToken: token), StatusCode.AlreadyExists);
        fixture.Available = true;
        var overlapping = request.Clone();
        overlapping.DocumentId = Id();
        overlapping.Source.ExternalDocumentId = Id();
        fixture.Set(overlapping.Source.ExternalDocumentId, "CHECKED_OK", Participant, "1", rows);
        await ExpectError(async () => await clerk.PostIncomingReceiptAsync(overlapping, cancellationToken: token), StatusCode.FailedPrecondition);
        await ExpectError(async () => await stock.PostTransferAsync(new PostTransferRequest
        {
            DocumentId = Id(), FromWarehouseId = warehouse.Id, ToWarehouseId = otherWarehouse.Id,
            Lines = { new StockMovementLine { ProductId = product.Id, LotId = early, QuantityMilli = 1000 } }
        }, cancellationToken: token), StatusCode.FailedPrecondition);

        var retail = Reference("UTD fixture retail prices");
        await commercial.AddPriceTypeAsync(retail, cancellationToken: token);
        var vat = new VatRate
        {
            Id = Id(), Code = $"receipt-{Guid.NewGuid():N}", Name = "UTD fixture VAT",
            SourceSystem = retail.SourceSystem, SourceId = Id(), Treatment = VatTreatment.Rate, EffectiveFrom = "2000-01-01"
        };
        await commercial.AddVatRateAsync(vat, cancellationToken: token);
        await commercial.SetProductPriceAsync(new ProductPrice
        {
            Id = Id(), ProductId = product.Id, PriceTypeId = retail.Id, VatCode = vat.Code, IncludesVat = true,
            AmountKopecks = 1590, SourceSystem = retail.SourceSystem, SourceId = Id(), EffectiveFrom = "2000-01-01"
        }, cancellationToken: token);
        var directory = Directory.CreateTempSubdirectory("retail-marking-receipt-");
        try
        {
            var cache = new StockCache(Path.Combine(directory.FullName, "stock.db"));
            using var checkout = await RegisterSession.SignInRegisterAsync(address.AbsoluteUri,
                Environment.GetEnvironmentVariable("RetailAdmin__Login")!, Environment.GetEnvironmentVariable("RetailAdmin__Password")!,
                cache, token);
            await checkout.SyncCatalogAsync(cache, token);
            await checkout.SyncAsync(cache, warehouse.Id, token);
            Require(cache.Find(checkout.Origin, warehouse.Id, product.Barcode).Single().QuantityMilli == 2000, "register sees received stock");
            var fiscal = new CashFiscalEmulator(Path.Combine(directory.FullName, "fiscal.db"));
            await fiscal.OpenShiftAsync(Guid.CreateVersion7(), new FiscalOperator(Guid.Parse(checkout.User.Id), checkout.User.Login), token);
            var unrelated = new SaleBasket(cache, checkout.Origin, retail.Id, DateOnly.FromDateTime(DateTime.Today), warehouse.Id);
            await checkout.ScanMarkingCodeAsync(unrelated, PiotEmulator.Scan(gtin, "UNKNOWN"), token);
            await ExpectError(() => checkout.SaveCashSaleAsync(cache, unrelated, warehouse.Id, 1590, fiscal, token), StatusCode.FailedPrecondition);
            var basket = new SaleBasket(cache, checkout.Origin, retail.Id, DateOnly.FromDateTime(DateTime.Today), warehouse.Id);
            await checkout.ScanMarkingCodeAsync(basket, second, token);
            var sale = await checkout.SaveCashSaleAsync(cache, basket, warehouse.Id, 1590, fiscal, token);
            await checkout.FiscalizeCashSalesAsync(cache, fiscal, token);
            await checkout.FlushCashSalesAsync(cache, token);
            Require((await Balance()).Lots.Single().LotId == early, "selling the second scan consumes its own lot before an older lot");

            var credentials = await CreateEmployee("manager");
            using var manager = await RegisterSession.SignInAsync(address.AbsoluteUri, credentials.Login, credentials.Password, token);
            var sourceSale = cache.FindCashReturnSource(checkout.Origin, sale.Id.ToString())!;
            var id = Guid.CreateVersion7();
            CashReturnQuantity[] quantity = [new(product.Id, 1000, MarkingCodes: [second])];
            var approval = await manager.ApproveReturnAsync(StockCache.ReturnApprovalRequest(id, sourceSale, checkout.User.Id, quantity), token);
            await cache.SaveCashReturnAsync(id, sale.Id, checkout.Origin, checkout.User, quantity, approval, fiscal, token, checkout);
            await checkout.FiscalizeCashSalesAsync(cache, fiscal, token);
            cache.ConfirmRefundPayout(id, checkout.Origin, checkout.User.Id);
            await checkout.FlushCashSalesAsync(cache, token);
            Require((await Balance()).Lots.Any(lot => lot.LotId == late && lot.QuantityMilli == 1000), "refund restores the traced lot");
            await VerifyWriteOffAsync();
            await checkout.SyncAsync(cache, warehouse.Id, token);
            Require(cache.Find(checkout.Origin, warehouse.Id, product.Barcode).Single().QuantityMilli == 1000,
                "write-off of the received code updates the register balance");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
        await VerifyProductionBatchesAsync();
        Console.WriteLine("GIS MT receipt passed: UTD, roles, code and quantity positions, replay, traced sale/refund, unit and dairy batch write-offs.");

        MarkingReceiptLot Lot(int line, string code, long cost) => new()
        {
            LineNumber = line, ProductId = product.Id, UnitCostKopecks = cost, DataMatrices = { code }
        };

        Task<GetBalanceReply> Balance() => stock.GetBalanceAsync(new GetBalanceRequest
        {
            WarehouseId = warehouse.Id, ProductId = product.Id
        }, cancellationToken: token).ResponseAsync;

        async Task<string> Supplier(string inn) => (await commercial.AddCounterpartyAsync(new AddCounterpartyRequest
        {
            Id = Id(), Name = "UTD fixture supplier", TaxId = inn, Supplier = true, SourceSystem = "gis_mt_receipt_fixture", SourceId = Id()
        }, cancellationToken: token)).Id;

        async Task<CallInvoker> Employee(string role)
        {
            var credentials = await CreateEmployee(role);
            return BenchmarkAccess.Authorized(channel, await BenchmarkAccess.LoginAsync(channel, address,
                credentials.Login, credentials.Password, token));
        }

        async Task<(string Login, string Password)> CreateEmployee(string role)
        {
            var password = Id();
            var created = await new Accounts.AccountsClient(admin).CreateUserAsync(new CreateUserRequest
            {
                Login = $"mt-receipt-{Guid.NewGuid():N}"[..25], Password = password, Roles = { role }
            }, cancellationToken: token);
            return (created.Login, password);
        }

        async Task VerifyProductionBatchesAsync()
        {
            var milk = Reference("UTD fixture dairy product");
            milk.Barcode = DemoCatalog.BarcodeFor(RandomNumberGenerator.GetInt32(1, 1_000_000_000));
            await stock.AddProductAsync(milk, cancellationToken: token);
            await stock.ConfigureProductAsync(new ConfigureProductRequest
            {
                ProductId = milk.Id, MarkingGroupId = 8,
                Profile = new ProductProfile { UnitId = unit.Id, QuantityKind = ProductQuantityKind.Piece }
            }, cancellationToken: token);
            var dairyGtin = milk.Barcode.PadLeft(14, '0');
            var batchA = dairyGtin + "261101-A";
            var batchB = dairyGtin + "261101-B";
            var input = new ReadMarkingReceiptRequest { ExternalDocumentId = Id(), ProductGroup = 8 };
            fixture.Set(input.ExternalDocumentId, "CHECKED_OK", Participant, "1",
                [new SourceProduct($"02{dairyGtin}373", "OSU", dairyGtin, "3", 1)], group: "milk");
            var balance = new GetBalanceRequest { WarehouseId = warehouse.Id, ProductId = milk.Id };
            var incoming = new PostMarkingReceiptRequest
            {
                Source = input, DocumentId = Id(), WarehouseId = warehouse.Id, SupplierId = supplier,
                Lots = { MilkLot(batchA, "D1", "D2"), MilkLot(batchB, "D3") }
            };
            var a = new BatchOperation(input.ExternalDocumentId, dairyGtin, batchA, 2, SupplierInn);
            var b = new BatchOperation(input.ExternalDocumentId, dairyGtin, batchB, 1, SupplierInn);
            fixture.BatchPages = [[a with { DocId = Id() }, a]];
            await ExpectError(async () => await clerk.ReadIncomingReceiptAsync(input, cancellationToken: token), StatusCode.FailedPrecondition);

            fixture.BatchPages = [[a with { Sinn = "9999999999" }, b]];
            await ExpectError(async () => await clerk.PostIncomingReceiptAsync(incoming, cancellationToken: token), StatusCode.FailedPrecondition);
            fixture.BatchPages = [[a with { DocId = Id() }, a], [b]];
            var preview = await clerk.ReadIncomingReceiptAsync(input, cancellationToken: token);
            Require(preview.Batches.Count == 2 && preview.Batches[0].ProductionBatchNumber == batchA && preview.Batches[0].Packages == 2
                && preview.Batches[1].ProductionBatchNumber == batchB && preview.Batches[1].Packages == 1,
                "dairy preview combines verified pages, excluding operations for another UTD");

            var wrongPart = incoming.Clone();
            wrongPart.Lots[0].ProductionBatchNumber = batchB;
            wrongPart.Lots[1].ProductionBatchNumber = batchA;
            await ExpectError(async () => await clerk.PostIncomingReceiptAsync(wrongPart, cancellationToken: token), StatusCode.FailedPrecondition);
            wrongPart.Lots[0].ProductionBatchNumber = gtin + "261101-A";
            await ExpectError(async () => await clerk.PostIncomingReceiptAsync(wrongPart, cancellationToken: token), StatusCode.InvalidArgument);
            var unnumbered = incoming.Clone();
            unnumbered.Lots[1].ProductionBatchNumber = "";
            await ExpectError(async () => await clerk.PostIncomingReceiptAsync(unnumbered, cancellationToken: token), StatusCode.FailedPrecondition);
            Require((await stock.GetBalanceAsync(balance, cancellationToken: token)).QuantityMilli == 0,
                "errors in the production batches leave inventory unchanged even when the total by GTIN is right");

            var placed = await clerk.PostIncomingReceiptAsync(incoming, cancellationToken: token);
            fixture.BatchPages = [];
            var repeated = await clerk.PostIncomingReceiptAsync(incoming, cancellationToken: token);
            var lotsByBatch = (await StockBalance()).Lots.ToDictionary(lot => lot.ProductionBatchNumber);
            Require(!placed.Duplicate && repeated.Duplicate && lotsByBatch.Count == 2
                && lotsByBatch[batchA].QuantityMilli == 2000 && lotsByBatch[batchB].QuantityMilli == 1000,
                "each production batch is stored separately and an exact replay avoids a second stock movement");

            var date = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var writeOff = new PrepareMarkingWriteOffRequest
            {
                Id = Id(), WarehouseId = warehouse.Id, ActionDate = date, ProductGroup = 8, Reason = MarkingWriteOffReason.Expiration,
                Packages = { new MarkingWriteOffPackage { LotId = lotsByBatch[batchB].LotId, DataMatrix = incoming.Lots[1].DataMatrices[0] } }
            };
            await ExpectError(async () => await clerk.PrepareWriteOffAsync(writeOff, cancellationToken: token), StatusCode.InvalidArgument);
            writeOff.Act = new MarkingWriteOffAct { Number = "DAIRY-01", Date = date };
            var submission = await SignedWriteOff(writeOff);
            using (var json = JsonDocument.Parse((await clerk.PrepareWriteOffAsync(writeOff, cancellationToken: token)).Document.Memory))
            {
                var body = json.RootElement;
                var row = body.GetProperty("products").EnumerateArray().Single();
                Require(body.GetProperty("document_type").GetString() == "OTHER" && body.GetProperty("document_number").GetString() == "DAIRY-01"
                    && body.GetProperty("primary_document_custom_name").GetString() == "Акт списания"
                    && row.GetProperty("gtin").GetString() == dairyGtin && row.GetProperty("part_number").GetString() == batchB
                    && row.GetProperty("gtin_quantity").GetInt32() == 1 && !row.TryGetProperty("cis", out _)
                    && !row.TryGetProperty("gtin_weight", out _), "expiration is prepared as a quantity for the selected dairy batch");
            }
            var substituted = writeOff.Clone();
            substituted.Packages[0].LotId = lotsByBatch[batchA].LotId;
            var substitutedSubmission = await SignedWriteOff(substituted);
            await ExpectError(async () => await clerk.SubmitWriteOffAsync(substitutedSubmission, cancellationToken: token), StatusCode.FailedPrecondition);
            Require((await StockBalance()).QuantityMilli == 3000 && fixture.BatchPosts == 0, "wrong-lot code never reaches GIS MT");

            fixture.BatchStatus = "IN_PROGRESS";
            await clerk.SubmitWriteOffAsync(submission, cancellationToken: token);
            var pending = await ExpectState(writeOff.Id, status => status.ExternalDocumentId.Length > 0);
            Require(pending.State == MarkingWriteOffState.Pending && (await StockBalance()).QuantityMilli == 3000,
                "the selected batch is reserved while GIS MT processes the document");
            var scope = StockExpiryScenario.Request(warehouse.Id, balance.ProductId, date, StockExpiryScope.MarkingTrackedLots);
            Require(StockExpiryScenario.Free(await stock.GetStockExpiryAsync(scope, cancellationToken: token)) == 2000,
                "expiry view includes two free tracked items and excludes the reserved selected batch");
            scope.Scope = StockExpiryScope.WithoutPackageTrace;
            Require(StockExpiryScenario.Free(await stock.GetStockExpiryAsync(scope, cancellationToken: token)) == 0,
                "tracked lots are not projected as lots without package trace");
            fixture.BatchStatus = "CHECKED_OK";
            var posted = await ExpectState(writeOff.Id, status => status.State != MarkingWriteOffState.Pending);
            var replay = await clerk.SubmitWriteOffAsync(submission, cancellationToken: token);
            Require(replay.Duplicate && replay.Status.Equals(posted) && posted.State == MarkingWriteOffState.Posted
                && (await StockBalance()).Lots.Single().ProductionBatchNumber == batchA && (await StockBalance()).QuantityMilli == 2000
                && fixture.BatchPosts == 1, "confirmation and replay spend only the chosen dairy batch once");

            var destruction = new PrepareMarkingWriteOffRequest
            {
                Id = Id(), WarehouseId = warehouse.Id, ActionDate = date, ProductGroup = 8, Reason = MarkingWriteOffReason.Destruction,
                Act = new MarkingWriteOffAct { Number = "DAIRY-02", Date = date }
            };
            destruction.Packages.AddRange(incoming.Lots[0].DataMatrices.Select(code => new MarkingWriteOffPackage
            {
                LotId = lotsByBatch[batchA].LotId, DataMatrix = code, WeightGrams = 405
            }));
            destruction.Packages[1].WeightGrams = 0;
            await ExpectError(async () => await clerk.PrepareWriteOffAsync(destruction, cancellationToken: token), StatusCode.InvalidArgument);
            destruction.Packages[1].WeightGrams = 420;
            fixture.LoseBatchReply = true;
            await clerk.SubmitWriteOffAsync(await SignedWriteOff(destruction), cancellationToken: token);
            var review = await ExpectState(destruction.Id, status => status.State != MarkingWriteOffState.Pending);
            Require(review.State == MarkingWriteOffState.NeedsReview && (await StockBalance()).QuantityMilli == 2000,
                "a lost dairy write-off reply holds inventory for review");
            var administrator = new Marking.MarkingClient(admin);
            var reconciliation = new ReconcileMarkingWriteOffRequest { Id = destruction.Id, ExternalDocumentId = posted.ExternalDocumentId };
            await ExpectError(async () => await administrator.ReconcileWriteOffAsync(reconciliation, cancellationToken: token), StatusCode.FailedPrecondition);
            reconciliation.ExternalDocumentId = fixture.LostBatchId ?? throw new InvalidOperationException("Missing batch document in fixture.");
            var recovered = await administrator.ReconcileWriteOffAsync(reconciliation, cancellationToken: token);
            Require(recovered.State == MarkingWriteOffState.Posted && (await StockBalance()).QuantityMilli == 0 && fixture.BatchPosts == 2,
                "exact reconciliation of the batch and total weight spends it without a second create request");

            Task<GetBalanceReply> StockBalance() => stock.GetBalanceAsync(balance, cancellationToken: token).ResponseAsync;

            async Task<SubmitMarkingWriteOffRequest> SignedWriteOff(PrepareMarkingWriteOffRequest pending)
            {
                var draft = await clerk.PrepareWriteOffAsync(pending, cancellationToken: token);
                Require(draft.DocumentType == "LK_GTIN_RECEIPT", "the signed document uses the batch write-off type");
                return new SubmitMarkingWriteOffRequest
                {
                    WriteOff = pending, DocumentSha256 = draft.DocumentSha256, DetachedSignature = draft.DocumentSha256
                };
            }

            async Task<MarkingWriteOffStatus> ExpectState(string id, Func<MarkingWriteOffStatus, bool> condition)
            {
                while (true)
                {
                    var status = await clerk.GetWriteOffAsync(new GetMarkingWriteOffRequest { Id = id }, cancellationToken: token);
                    if (condition(status)) return status;
                    await Task.Delay(TimeSpan.FromMilliseconds(150), token);
                }
            }

            MarkingReceiptLot MilkLot(string batch, params string[] serials)
            {
                var lot = new MarkingReceiptLot
                {
                    LineNumber = 1, ProductId = milk.Id, UnitCostKopecks = 100, ProductionBatchNumber = batch
                };
                lot.DataMatrices.AddRange(serials.Select(serial => PiotEmulator.Scan(dairyGtin, serial)));
                return lot;
            }
        }

        async Task VerifyWriteOffAsync()
        {
            var exchange = new IntegrationExchange.IntegrationExchangeClient(admin);
            var date = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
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
                    Id = Id(), Adapter = "gis-mt", Operation = "write-off", EffectiveFrom = date, Enabled = true,
                    SecretReference = "gis_mt_fixture"
                }, cancellationToken: token);
            }
            var writeOff = new PrepareMarkingWriteOffRequest
            {
                Id = Id(), WarehouseId = warehouse.Id, ActionDate = date, ProductGroup = 13,
                Reason = MarkingWriteOffReason.Destruction,
                Packages = { new MarkingWriteOffPackage { LotId = early, DataMatrix = second } }
            };
            await ExpectError(() => Submit(writeOff), StatusCode.FailedPrecondition);
            writeOff.Packages[0].LotId = late;
            await Submit(writeOff);
            while (true)
            {
                var result = await clerk.GetWriteOffAsync(new GetMarkingWriteOffRequest { Id = writeOff.Id }, cancellationToken: token);
                if (result.State != MarkingWriteOffState.Pending)
                {
                    Require(result.State == MarkingWriteOffState.Posted && (await Balance()).Lots.Single().LotId == early,
                        "write-off with the received code spends its matching lot");
                    return;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(150), token);
            }

            async Task Submit(PrepareMarkingWriteOffRequest pending)
            {
                var draft = await clerk.PrepareWriteOffAsync(pending, cancellationToken: token);
                await clerk.SubmitWriteOffAsync(new SubmitMarkingWriteOffRequest
                {
                    WriteOff = pending, DocumentSha256 = draft.DocumentSha256, DetachedSignature = ByteString.CopyFrom(draft.DocumentSha256.Span)
                }, cancellationToken: token);
            }
        }
    }

    private static AddReferenceRequest Reference(string name) =>
        new() { Id = Id(), Name = name, SourceSystem = "gis_mt_receipt_fixture", SourceId = Id() };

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
        try { await action(); }
        catch (RpcException problem) when (problem.StatusCode == expected) { return; }
        throw new InvalidOperationException($"Expected gRPC error {expected}.");
    }

    private sealed record SourceProduct(string Code, string CodeType, string? Gtin, string? Quantity, int StrNum);

    private sealed record BatchOperation(string DocId, string Gtin, string PartNumber, long Quantity, string Sinn)
    {
        public string DocType => "UNIVERSAL_TRANSFER_DOCUMENT";
        public string Inn => Participant;
        public string Rinn => Participant;
        public int[] ProductGroups => [8];
    }

    private sealed class Fixture
    {
        private readonly ConcurrentDictionary<string, object> _documents = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<Guid, (string Group, string Type, JsonElement Body)> _writeOffs = new();
        public volatile bool Available = true;
        public volatile BatchOperation[][] BatchPages = [];
        public volatile string BatchStatus = "CHECKED_OK";
        public volatile bool LoseBatchReply;
        public volatile string? LostBatchId;
        public int BatchPosts => _writeOffs.Values.Count(item => item.Group == "milk");

        public void Set(string id, string status, string receiver, string accepted, SourceProduct[] products,
            int? productCount = null, string group = "water") =>
            _documents[id] = new
            {
                number = id, receiverInn = receiver, senderInn = SupplierInn, status, input = true,
                type = "UNIVERSAL_TRANSFER_DOCUMENT", productGroup = new[] { group },
                body = new { upd = "001", updDate = "2026-12-01T00:00:00Z", acceptanceCode = accepted, products, productsTotal = productCount ?? products.Length }
            };

        public WebApplication CreateHost(int port)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, port));
            var app = builder.Build();
            app.MapGet("/api/v4/true-api/doc/{id}/info", Read);
            app.MapPost("/api/v3/true-api/warehouse/operations", (Func<HttpContext, Task<IResult>>)ReadBatchOperations);
            app.MapPost("/api/v3/true-api/lk/documents/create", (Func<HttpContext, Task<IResult>>)WriteOff);
            app.MapGet("/api/v4/true-api/doc/list", (Func<HttpContext, IResult>)WriteOffStatus);
            return app;
        }

        private async Task<IResult> ReadBatchOperations(HttpContext context)
        {
            if (context.Request.Headers.Authorization != $"Bearer {Token}")
            {
                return Results.Unauthorized();
            }
            var input = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: context.RequestAborted);
            var pagination = input.GetProperty("pagination");
            var page = pagination.GetProperty("page").GetInt32();
            var take = pagination.GetProperty("perPage").GetInt32();
            var date = input.GetProperty("docDateTimeInterval");
            Require(date.GetProperty("from").GetString() == "2026-12-01" && date.GetProperty("to").GetString() == "2026-12-01"
                && input.GetProperty("customGroupBy")[0].GetString() == "partNumber" && take <= 1000,
                "batch request must select the invoice date and group by production batch");
            var pages = BatchPages;
            var operations = page < pages.Length ? pages[page] : [];
            Require(operations.All(item => input.GetProperty("gtins").EnumerateArray().Any(gtin => gtin.GetString() == item.Gtin)),
                "the receipt requests the relevant GTINs");
            return Results.Json(new
            {
                code = 0, pagination = new { page, perPage = take, isLastPage = page >= pages.Length - 1 }, operations
            });
        }

        private IResult Read(string id, HttpContext context)
        {
            if (!Available) return Results.StatusCode(503);
            if (context.Request.Headers.Authorization != $"Bearer {Token}" || context.Request.Query["body"] != "true")
                return Results.Unauthorized();
            if (_documents.TryGetValue(id, out var document)) return Results.Json(new[] { document });
            if (Guid.TryParse(id, out var outgoing) && _writeOffs.TryGetValue(outgoing, out var saved)
                && context.Request.Query["pg"] == saved.Group)
            {
                return Results.Json(new[] { new { number = outgoing, type = saved.Type, senderInn = Participant, input = false, body = saved.Body } });
            }
            return Results.NotFound();
        }

        private async Task<IResult> WriteOff(HttpContext context)
        {
            var group = context.Request.Query["pg"].ToString();
            if (context.Request.Headers.Authorization != $"Bearer {Token}" || group is not ("water" or "milk"))
                return Results.Unauthorized();
            var envelope = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: context.RequestAborted);
            var document = envelope.GetProperty("product_document").GetBytesFromBase64();
            var type = envelope.GetProperty("type").GetString()!;
            Require(type == (group == "milk" ? "LK_GTIN_RECEIPT" : "LK_RECEIPT") && envelope.GetProperty("document_format").GetString() == "MANUAL",
                "the provider receives the document type matching the accounting method");
            Require(envelope.GetProperty("signature").GetBytesFromBase64().AsSpan().SequenceEqual(SHA256.HashData(document)),
                "the signed write-off envelope does not match");
            using var json = JsonDocument.Parse(document);
            var body = json.RootElement;
            if (group == "milk" && body.GetProperty("action").GetString() == "DESTRUCTION")
            {
                var product = body.GetProperty("products").EnumerateArray().Single();
                Require(body.GetProperty("document_type").GetString() == "DESTRUCTION_ACT" && !body.TryGetProperty("primary_document_custom_name", out _)
                    && product.GetProperty("gtin_quantity").GetInt32() == 2 && product.GetProperty("gtin_weight").GetInt32() == 825,
                    "two variable-weight packages in one batch carry the total count and weight");
            }
            var id = Guid.NewGuid();
            _writeOffs[id] = (group, type, body.Clone());
            if (group == "milk" && LoseBatchReply)
            {
                LostBatchId = id.ToString();
                return Results.StatusCode(503);
            }
            return Results.Text(id.ToString());
        }

        private IResult WriteOffStatus(HttpContext context)
        {
            var query = context.Request.Query;
            if (context.Request.Headers.Authorization != $"Bearer {Token}" || !Guid.TryParse(query["number"], out var id)
                || !_writeOffs.TryGetValue(id, out var saved) || query["pg"] != saved.Group || query["documentType"] != saved.Type
                || query["senderInn"] != Participant) return Results.NotFound();
            return Results.Json(new
            {
                results = new[] { new { number = id, type = saved.Type, senderInn = Participant, input = false,
                    status = saved.Group == "milk" ? BatchStatus : "CHECKED_OK" } }
            });
        }
    }
}

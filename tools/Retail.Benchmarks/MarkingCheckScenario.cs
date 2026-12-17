using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Inventory.V1;
using Retail.Marking.V1;
using Retail.Register;

internal static partial class MarkingCheckScenario
{
    public static async Task RunAsync(Uri address, int port)
    {
        using var limit = ScenarioBudget.Start(45);
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var stock = new Stock.StockClient(admin);
        var adminMarking = new Marking.MarkingClient(admin);
        var cashier = await LoginAs("cashier");
        var otherCashier = await LoginAs("cashier");
        var stockClerk = await LoginAs("stock_clerk");
        var anonymous = new Marking.MarkingClient(channel);

        var unit = await stock.AddMeasurementUnitAsync(new AddMeasurementUnitRequest
        {
            Id = NewId(), Name = "Marking fixture unit", Symbol = "шт.", SourceSystem = "marking_fixture", SourceId = NewId()
        }, cancellationToken: token);
        var products = new Dictionary<int, AddReferenceRequest>();
        foreach (var group in new[] { 0, 8, 13, 999 })
        {
            var product = Reference($"Marking fixture group {group}");
            product.Barcode = DemoCatalog.BarcodeFor(RandomNumberGenerator.GetInt32(1, 1_000_000_000));
            await stock.AddProductAsync(product, cancellationToken: token);
            products.Add(group, product);
            var config = Configuration(product, group);
            await stock.ConfigureProductAsync(config, cancellationToken: token);
            Require((await stock.ConfigureProductAsync(config, cancellationToken: token)).Duplicate, "configuration replay");
        }

        var milk = products[8];
        var legacyConfig = Configuration(milk, 8);
        legacyConfig.ClearMarkingGroupId();
        Require((await stock.ConfigureProductAsync(legacyConfig, cancellationToken: token)).Duplicate, "legacy configuration");
        Require((await stock.GetProductAsync(new GetProductRequest { ProductId = milk.Id }, cancellationToken: token))
            .MarkingGroupId == 8, "catalog has kept the assigned marking group");
        var invalidConfig = Configuration(milk, -1);
        await ExpectError(async () => await stock.ConfigureProductAsync(invalidConfig, cancellationToken: token),
            StatusCode.InvalidArgument, "negative group");

        var emulator = new PiotEmulator(new Dictionary<string, int>
        {
            [Gtin(milk)] = 8,
            [Gtin(products[13])] = 13
        });
        await using var host = emulator.CreateHost(port);
        await host.StartAsync(token);
        var valid = Request(Code("pass"));

        await ExpectError(async () => await anonymous.CheckCodesAsync(valid, cancellationToken: token),
            StatusCode.Unauthenticated, "anonymous access");
        await ExpectError(async () => await Check(stockClerk, valid), StatusCode.PermissionDenied, "stock clerk access");
        await ExpectError(async () => await Check(cashier, Request()), StatusCode.InvalidArgument, "empty check");
        await ExpectError(async () => await Check(cashier, Request(new MarkingCode { ProductId = milk.Id, DataMatrix = "1234" })),
            StatusCode.InvalidArgument, "barcode instead of Data Matrix");
        var duplicateScan = Code("duplicate-scan");
        var changedTail = duplicateScan.Clone();
        changedTail.DataMatrix = changedTail.DataMatrix.Replace("93TEST", "93EDIT", StringComparison.Ordinal);
        await ExpectError(async () => await Check(cashier, Request(duplicateScan, changedTail)),
            StatusCode.InvalidArgument, "same GTIN and serial with altered verification tail");
        await ExpectError(async () => await Check(cashier, Request(Code("pass", 999))),
            StatusCode.FailedPrecondition, "unconfigured group");
        await ExpectError(async () => await Check(cashier, Request(Code("pass", 0))),
            StatusCode.FailedPrecondition, "product without marking group");
        var wrongProduct = Code("pass");
        wrongProduct.ProductId = products[13].Id;
        await ExpectError(async () => await Check(cashier, Request(wrongProduct)),
            StatusCode.InvalidArgument, "marking GTIN belongs to a different SKU");
        wrongProduct.ProductId = NewId();
        await ExpectError(async () => await Check(cashier, Request(wrongProduct)),
            StatusCode.NotFound, "unknown SKU");
        Require(emulator.Calls == 0, "access and malformed input are rejected before contacting TS Piot");

        var result = await Check(cashier, Request(Code("pass"), Code("blocked"), Code("wrong-group"), Code("expired"),
            Code("sold"), Code("unknown"), Code("invalid"), Code("unverified"), Code("not-applied"),
            Code("not-in-circulation"), Code("without-date", 13), Code("wrong-owner", 13)));
        Require(result.Checks.Select(check => check.Reason).SequenceEqual(new[]
        {
            "", "blocked", "product-group-mismatch", "expired", "sold", "not-found", "invalid",
            "verification-failed", "not-applied", "not-in-circulation", "", "owner-mismatch"
        }), "each result follows request order even when TS Piot reverses the response");
        Require(result.Checks.All(check => check.Status == (check.Reason.Length == 0
                ? MarkingCheckStatus.Passed : MarkingCheckStatus.Rejected)
            && Guid.TryParse(check.RequestId, out _) && check.RequestTimestampMilliseconds > 0),
            "statuses and check details are returned for each scan");

        foreach (var fixture in new[]
        {
            "busy", "maintenance", "slow", "bad-json", "oversize", "duplicate-row", "different-code", "different-gtin",
            "offline", "missing-verified", "remote-error", "without-date"
        })
        {
            await ExpectError(async () => await Check(cashier, Request(Code(fixture))),
                StatusCode.Unavailable, fixture);
        }

        await ExpectError(async () => await Check(cashier, Request(Code("pass"), Code("missing-row"))),
            StatusCode.Unavailable, "partial batch");
        var repeat = await Check(otherCashier, valid);
        var adminRepeat = await Check(adminMarking, valid);
        Require(repeat.Checks.Single().Status == MarkingCheckStatus.Passed
            && adminRepeat.Checks.Single().Status == MarkingCheckStatus.Passed
            && repeat.Checks.Single().RequestId != adminRepeat.Checks.Single().RequestId,
            "repeated check after a failure is a fresh lookup for each authorized user");

        var warehouse = Reference("Marking fixture warehouse");
        await stock.AddWarehouseAsync(warehouse, cancellationToken: token);
        var incoming = new AcceptedPackagesFixture(admin);
        await using var gis = incoming.CreateHost();
        await gis.StartAsync(token);
        await incoming.ReceiveAsync(warehouse.Id, milk, 8, 100, "", token, "busy-on-pay");
        await incoming.ReceiveAsync(warehouse.Id, milk, 8, 200, "", token, "released-by-cancel", "spare");
        var tracedReceipt = (await stock.GetBalanceAsync(new() { ProductId = milk.Id, WarehouseId = warehouse.Id },
            cancellationToken: token)).Lots.Single(lot => lot.UnitCostKopecks == 100).ReceiptDocumentId;
        await ExpectError(async () => await stock.ReverseDocumentAsync(new() { DocumentId = NewId(), ReversesDocumentId = tracedReceipt },
            cancellationToken: token), StatusCode.FailedPrecondition, "ordinary reversal cannot undo an accepted marked shipment");
        await ExpectError(async () => await stock.PostSupplierReturnAsync(new() { DocumentId = NewId(), OriginalDocumentId = tracedReceipt,
            Lines = { new SaleLine { ProductId = milk.Id, QuantityMilli = 1000 } } }, cancellationToken: token),
            StatusCode.FailedPrecondition, "ordinary supplier return cannot remove a traced package");
        var sale = new PostSaleRequest
        {
            DocumentId = NewId(), WarehouseId = warehouse.Id,
            Lines = { new SaleLine { ProductId = milk.Id, QuantityMilli = 1000 } }
        };
        await ExpectError(async () => await stock.PostSaleAsync(sale, cancellationToken: token),
            StatusCode.FailedPrecondition, "unverified sale refused by server");

        var retail = Reference("Marking fixture retail price");
        var commercial = new Commercial.CommercialClient(admin);
        await commercial.AddPriceTypeAsync(retail, cancellationToken: token);
        var vat = new VatRate
        {
            Id = NewId(), Code = $"mark-{Guid.NewGuid():N}", Name = "Marking fixture VAT", SourceSystem = retail.SourceSystem,
            SourceId = NewId(), Treatment = VatTreatment.Rate, EffectiveFrom = "2000-01-01"
        };
        await commercial.AddVatRateAsync(vat, cancellationToken: token);
        await commercial.SetProductPriceAsync(new ProductPrice
        {
            Id = NewId(), ProductId = milk.Id, PriceTypeId = retail.Id, VatCode = vat.Code, IncludesVat = true,
            AmountKopecks = 1590, SourceSystem = retail.SourceSystem, SourceId = NewId(), EffectiveFrom = "2000-01-01"
        }, cancellationToken: token);

        using var session = await RegisterSession.SignInAsync(address.AbsoluteUri,
            Environment.GetEnvironmentVariable("RetailAdmin__Login")!, Environment.GetEnvironmentVariable("RetailAdmin__Password")!,
            token);
        var directory = Directory.CreateTempSubdirectory("retail-marking-check-");
        try
        {
            var cache = new StockCache(Path.Combine(directory.FullName, "stock-cache.db"));
            await session.SyncCatalogAsync(cache, token);
            Require(cache.FindCatalogProduct(session.Origin, milk.Barcode)?.MarkingGroupId == 8,
                "marking group is available in the register catalog");
            var date = DateOnly.FromDateTime(DateTime.Today);
            var basket = new SaleBasket(cache, session.Origin, retail.Id, date, warehouse.Id);
            await ExpectBasketError(() => Task.FromResult(basket.AddBarcode(milk.Barcode, 1000)),
                BasketError.MarkingVerificationRequired);
            Require(basket.Lines.Count == 0, "the marked SKU did not enter the ordinary basket");
            var blocked = await session.ScanMarkingCodeAsync(basket, Code("blocked").DataMatrix, token);
            Require(blocked is { Line: null, RejectionReason: "blocked" } && basket.Lines.Count == 0, "blocked mark has no line");
            var retryCode = Code("retry").DataMatrix;
            await ExpectError(async () => await session.ScanMarkingCodeAsync(basket, retryCode, token),
                StatusCode.Unavailable, "first attempt at the register");
            Require(basket.Lines.Count == 0, "a communication failure leaves the basket empty");
            var first = await session.ScanMarkingCodeAsync(basket, "]d2" + retryCode + "\r\n", token);
            Require(first.Line is { QuantityMilli: 1000, TotalKopecks: 1590, MarkingCodes: { Count: 1 } }
                && first.Line.Product.Id == milk.Id && first.Line.MarkingCodes[0].Code == retryCode
                && Guid.TryParse(first.Line.MarkingCodes[0].RequestId, out _),
                "successful repeat stores the full GS1 code and check details on the priced SKU");

            var callsBeforeRepeat = emulator.Calls;
            await ExpectBasketError(() => session.ScanMarkingCodeAsync(basket,
                retryCode.Replace("93TEST", "93EDIT", StringComparison.Ordinal), token), BasketError.MarkingCodeDuplicate);
            var nextCode = Code("second-pack").DataMatrix;
            var concurrent = await Task.WhenAll(TryScan(), TryScan());
            Require(concurrent.Count(accepted => accepted) == 1 && emulator.Calls == callsBeforeRepeat + 1
                && basket.Lines.Single() is { QuantityMilli: 2000, TotalKopecks: 3180, MarkingCodes.Count: 2 },
                "simultaneous duplicate scans of a second pack produce one lookup and add one unit");
            await ExpectBasketError(() => Task.FromResult(basket.SetQuantity(milk.Id, 3000)), BasketError.MarkingQuantityFromScans);
            await ExpectBasketError(() => Task.FromResult(basket.SetQuantity(milk.Id, 1000)), BasketError.MarkingQuantityFromScans);

            cache.HoldBasket(basket, warehouse.Id, session.User);
            cache = new StockCache(Path.Combine(directory.FullName, "stock-cache.db"));
            var held = cache.ListHeldBaskets(session.Origin, session.User).Single();
            var restored = cache.OpenHeldBasket(session.Origin, session.User, held.Id, held.Revision, date);
            Require(restored.ReceiptId == basket.ReceiptId
                && restored.Lines.Single().MarkingCodes!.SequenceEqual(basket.Lines.Single().MarkingCodes!),
                "held basket restores the exact scanned codes and their check evidence");
            await ExpectBasketError(() => session.ScanMarkingCodeAsync(restored, nextCode, token), BasketError.MarkingCodeDuplicate);

            var fiscal = new CashFiscalEmulator(Path.Combine(directory.FullName, "fiscal.db"));
            var terminal = new CardTerminalEmulator(Path.Combine(directory.FullName, "terminal.db"));
            await ExpectPaymentBlock(() => cache.SaveCashSaleAsync(restored, warehouse.Id, session.User, 3180, fiscal, token));
            await ExpectPaymentBlock(() => cache.PayByCardAsync(restored, warehouse.Id, session.User, fiscal, terminal, token));
            Require(cache.FindCashReceipt(restored.ReceiptId) is null && cache.FindPendingCardSale(session.Origin, session.User.Id) is null,
                "blocked payments create neither a receipt nor a card payment");

            restored.Remove(milk.Id);
            var rescanned = await session.ScanMarkingCodeAsync(restored, nextCode, token);
            Require(rescanned.Line is { QuantityMilli: 1000, MarkingCodes.Count: 1 }
                && rescanned.Line.MarkingCodes[0].RequestId != basket.Lines.Single().MarkingCodes![1].RequestId,
                "after removing the line, a scan makes a new check");

            var abandoned = new SaleBasket(cache, session.Origin, retail.Id, date, warehouse.Id);
            var late = session.ScanMarkingCodeAsync(abandoned, Code("late").DataMatrix, token);
            await emulator.LateRequest.WaitAsync(token);
            var abandonedId = abandoned.ReceiptId;
            abandoned.Clear();
            emulator.ReleaseLateResponse();
            await ExpectBasketError(() => late, BasketError.HeldBasketChanged);
            Require(abandoned.ReceiptId != abandonedId && abandoned.Lines.Count == 0,
                "late verification cannot repopulate a cancelled basket");

            using (var checkout = await RegisterSession.SignInRegisterAsync(address.AbsoluteUri,
                Environment.GetEnvironmentVariable("RetailAdmin__Login")!, Environment.GetEnvironmentVariable("RetailAdmin__Password")!,
                cache, token))
            {
                await VerifyMarkedCashSaleAsync(checkout, channel, cache, stock, fiscal, emulator,
                    Path.Combine(directory.FullName, "stock-cache.db"), warehouse.Id, retail.Id, milk.Id,
                    date, serial => Code(serial).DataMatrix, token);
            }

            await VerifyOrdinaryLotHoldAsync(channel, stock, commercial, incoming, products[0], milk, retail.Id, vat.Code,
                Code("ordinary-expiry-hold").DataMatrix, token);

            var ambiguous = Reference("Second SKU with the same GTIN");
            ambiguous.Barcode = Gtin(milk);
            await stock.AddProductAsync(ambiguous, cancellationToken: token);
            await session.SyncCatalogAsync(cache, token);
            var callsBeforeAmbiguous = emulator.Calls;
            await ExpectBasketError(() => session.ScanMarkingCodeAsync(abandoned, Code("ambiguous").DataMatrix, token),
                BasketError.MarkingGtinAmbiguous);
            Require(emulator.Calls == callsBeforeAmbiguous && abandoned.Lines.Count == 0,
                "conflicting GTIN aliases require catalog correction before contacting TS Piot");

            await stock.ConfigureProductAsync(Configuration(milk, 0), cancellationToken: token);
            await session.SyncCatalogAsync(cache, token);
            Require(cache.FindCatalogProduct(session.Origin, milk.Barcode)?.MarkingGroupId == 0,
                "explicit group clearing arrives via incremental catalog synchronization");
            var tracedSnapshot = await stock.GetInventorySnapshotAsync(new()
            {
                WarehouseId = warehouse.Id, ProductId = milk.Id
            }, cancellationToken: token);
            foreach (var counted in new[] { 0L, 2000L })
            {
                await ExpectError(async () => await stock.PostInventoryCountAsync(new()
                {
                    DocumentId = NewId(), WarehouseId = warehouse.Id, CacheEpoch = tracedSnapshot.CacheEpoch,
                    Lines = { new InventoryCountLine { ProductId = milk.Id, LotId = tracedSnapshot.Balance.Lots.Single().LotId,
                        CountedQuantityMilli = counted, ExpectedRevision = tracedSnapshot.Revision } }
                }, cancellationToken: token), StatusCode.FailedPrecondition, "ordinary count cannot mutate a traced lot after reclassification");
            }
            await ExpectError(async () => await stock.PostSaleAsync(sale, cancellationToken: token),
                StatusCode.FailedPrecondition, "clearing the catalog flag does not erase the lot's package trace");
            await ExpectPaymentBlock(() => cache.SaveCashSaleAsync(restored, warehouse.Id, session.User, 1590, fiscal, token));
            Require((await stock.GetBalanceAsync(new GetBalanceRequest { WarehouseId = warehouse.Id, ProductId = milk.Id },
                cancellationToken: token)).QuantityMilli == 1000, "marked sale, refund and resale leave one traced package");

            async Task<bool> TryScan()
            {
                try
                {
                    return (await session.ScanMarkingCodeAsync(basket, nextCode, token)).Line is not null;
                }
                catch (BasketException exception) when (exception.Error == BasketError.MarkingCodeDuplicate)
                {
                    return false;
                }
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }

        await host.StopAsync(token);
        await ExpectError(async () => await Check(cashier, valid), StatusCode.FailedPrecondition, "milk group was cleared");
        await ExpectError(async () => await Check(cashier, Request(Code("pass", 13))), StatusCode.Unavailable, "module stopped");
        Console.WriteLine("Marking checks verified through gRPC and the TS Piot v3 HTTP emulator.");
        Console.WriteLine("Catalog assignment, GTIN binding, register synchronization and refusal of unverified sales verified.");
        Console.WriteLine("Register marking scans verified: retry, duplicate GS1 identity, quantity, held basket and payment guards.");
        Console.WriteLine("Marked cash checkout verified: checks at payment, lot and code reservations, fiscal tags, lost reply and exactly-once stock posting.");
        Console.WriteLine("Marked cash cancellation verified: restart, repeated cancellation, release of stock and codes, and fiscal outcome guards.");
        Console.WriteLine("Marked cash returns verified: original code and lot, manager approval, lost fiscal reply, one refund and fresh sale checks.");

        Task<CheckMarkingCodesReply> Check(Marking.MarkingClient client, CheckMarkingCodesRequest request) =>
            client.CheckCodesAsync(request, cancellationToken: token).ResponseAsync;

        ConfigureProductRequest Configuration(AddReferenceRequest product, int group) => new()
        {
            ProductId = product.Id, MarkingGroupId = group,
            Profile = new ProductProfile { UnitId = unit.Id, QuantityKind = ProductQuantityKind.Piece }
        };

        MarkingCode Code(string serial, int group = 8) =>
            new() { ProductId = products[group].Id, DataMatrix = PiotEmulator.Scan(Gtin(products[group]), serial) };

        async Task<Marking.MarkingClient> LoginAs(string role)
        {
            var accounts = new Accounts.AccountsClient(admin);
            var password = Guid.NewGuid().ToString("N");
            var user = await accounts.CreateUserAsync(new CreateUserRequest
            {
                Login = $"marking-{Guid.NewGuid():N}"[..25], Password = password, Roles = { role }
            }, cancellationToken: token);
            var session = await BenchmarkAccess.LoginAsync(channel, address, user.Login, password, token);
            return new Marking.MarkingClient(BenchmarkAccess.Authorized(channel, session));
        }
    }

    private static async Task VerifyMarkedCashSaleAsync(RegisterSession checkout, GrpcChannel channel, StockCache cache, Stock.StockClient stock,
        CashFiscalEmulator fiscal, PiotEmulator emulator, string cachePath, string warehouse, string priceType, string product,
        DateOnly date, Func<string, string> scan, CancellationToken token)
    {
        var fiscalOperator = new FiscalOperator(Guid.Parse(checkout.User.Id), checkout.User.Login);
        var shift = await fiscal.OpenShiftAsync(Guid.CreateVersion7(), fiscalOperator, token);
        var rejected = new SaleBasket(cache, checkout.Origin, priceType, date, warehouse);
        Require((await checkout.ScanMarkingCodeAsync(rejected, scan("blocked-on-pay"), token)).Line is not null,
            "a mark can pass at scanning and be blocked at payment");
        try
        {
            await checkout.SaveCashSaleAsync(cache, rejected, warehouse, 1590, fiscal, token);
            throw new InvalidOperationException("The update from TS Piot should prevent the payment.");
        }
        catch (MarkingSaleRejectedException exception) when (exception.Reason == "blocked")
        {
            Require(cache.FindCashReceipt(rejected.ReceiptId) is null && await Balance() == 3000,
                "checkout rejection leaves stock and the fiscal queue unchanged");
        }
        rejected.Clear();

        var toCancel = new SaleBasket(cache, checkout.Origin, priceType, date, warehouse);
        var reusable = scan("released-by-cancel");
        await checkout.ScanMarkingCodeAsync(toCancel, reusable, token);
        var cancelled = await checkout.SaveCashSaleAsync(cache, toCancel, warehouse, 1590, fiscal, token);
        Require(cache.FindMarkedCancellationCandidate(checkout.Origin, checkout.User.Id) == cancelled.Id && await Balance() == 3000,
            "an unfiscalized marked receipt is offered for cancellation without posting stock");
        var otherDevice = new CashFiscalEmulator(cachePath + ".other-fiscal");
        Require(await checkout.CancelMarkedCashSaleAsync(cache, cancelled.Id, otherDevice, token) == MarkedFiscalCancellation.Unknown,
            "another device cannot confirm that a marked receipt was not issued");
        var stockProbe = new PostWriteOffRequest
        {
            DocumentId = NewId(), WarehouseId = warehouse, Reason = "check marked cancellation",
            Lines = { new StockMovementLine { ProductId = product, QuantityMilli = 3000 } }
        };
        await ExpectError(async () => await stock.PostWriteOffAsync(stockProbe, cancellationToken: token),
            StatusCode.FailedPrecondition, "unverified cancellation keeps all lot reservations");

        using (var interrupted = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var device = new InterruptAfterMarkedCancellation(fiscal, interrupted);
            await ExpectError(async () => await checkout.CancelMarkedCashSaleAsync(cache, cancelled.Id, device, interrupted.Token),
                StatusCode.Cancelled, "interruption after recording cancellation on fiscal device");
        }
        cache = new StockCache(cachePath);
        Require(cache.FindMarkedCancellationCandidate(checkout.Origin, checkout.User.Id) == cancelled.Id,
            "cancellation waiting for server survives restart");
        await checkout.FiscalizeCashSalesAsync(cache, fiscal, token);
        Require(await fiscal.ReadMarkedPositionsAsync(cancelled.Id, token) is { Count: 0 }
            && cache.FindFiscalConfirmation(cancelled.Id) is null && await Balance() == 3000,
            "cancelled receipt no longer enters the local fiscal queue");
        await checkout.FlushCashSalesAsync(cache, token);
        Require(cache.FindMarkedCancellationCandidate(checkout.Origin, checkout.User.Id) is null
            && await checkout.CancelMarkedCashSaleAsync(cache, cancelled.Id, fiscal, token) == MarkedFiscalCancellation.Cancelled,
            "queued cancellation and exact user retry confirm the same result");
        try
        {
            await checkout.SaveCashSaleAsync(cache, toCancel, warehouse, 1590, fiscal, token);
            throw new InvalidOperationException("The same marked receipt cannot be sold again.");
        }
        catch (CashPaymentException exception) when (exception.Error == CashPaymentError.MarkedReceiptCancelled)
        {
            Require(cache.FindFiscalConfirmation(cancelled.Id) is null, "cancelled receipt stays unfiscalized");
        }

        var sale = new SaleBasket(cache, checkout.Origin, priceType, date, warehouse);
        var firstCode = scan("busy-on-pay");
        var secondCode = reusable;
        await checkout.ScanMarkingCodeAsync(sale, firstCode, token);
        await checkout.ScanMarkingCodeAsync(sale, secondCode, token);
        var preliminary = sale.Lines.Single().MarkingCodes!.ToArray();
        await ExpectError(async () => await checkout.SaveCashSaleAsync(cache, sale, warehouse, 3200, fiscal, token),
            StatusCode.Unavailable, "TS Piot outage at payment");
        Require(cache.FindCashReceipt(sale.ReceiptId) is null && await Balance() == 3000,
            "server outage at checkout holds the local intent and creates no payment");
        var held = cache.ListHeldBaskets(checkout.Origin, checkout.User).Single(row => row.Id == sale.ReceiptId);
        sale = cache.OpenHeldBasket(checkout.Origin, checkout.User, held.Id, held.Revision, date);
        var saved = await checkout.SaveCashSaleAsync(cache, sale, warehouse, 3200, fiscal, token);
        var calls = emulator.Calls;
        var replay = await checkout.SaveCashSaleAsync(cache, sale, warehouse, 3200, fiscal, token);
        Require(saved.Marking is not null && saved.ChangeKopecks == 20
            && replay.Marking == saved.Marking && emulator.Calls == calls
            && saved.Lines.Single().MarkingCodes!.Zip(preliminary).All(pair => pair.First.RequestId != pair.Second.RequestId),
            "payment uses new checks and an exact local replay preserves the authorization");

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var bound = await new Accounts.AccountsClient(channel).LoginAsync(new LoginRequest
        {
            Login = Environment.GetEnvironmentVariable("RetailAdmin__Login"),
            Password = Environment.GetEnvironmentVariable("RetailAdmin__Password"),
            RegisterId = saved.RegisterId.ToString(),
            RegisterReceiptPublicKey = ByteString.CopyFrom(key.ExportSubjectPublicKeyInfo())
        }, cancellationToken: token);
        var boundStock = new Stock.StockClient(BenchmarkAccess.Authorized(channel, bound));
        var cancellation = new CancelMarkedSaleRequest
        {
            ReceiptId = cancelled.Id.ToString(), RegisterId = cancelled.RegisterId.ToString(), CacheEpoch = cancelled.CatalogEpoch,
            FiscalDeviceId = shift.DeviceId.ToString(), FiscalShiftId = shift.Id.ToString(), AuthorizationId = cancelled.Marking!.Id.ToString()
        };
        Require((await boundStock.CancelMarkedSaleAsync(cancellation, cancellationToken: token)).ReceiptId == cancellation.ReceiptId,
            "repeated remote cancellation acknowledges the original request");
        var conflictingCancellation = cancellation.Clone();
        conflictingCancellation.FiscalShiftId = NewId();
        await ExpectError(async () => await boundStock.CancelMarkedSaleAsync(conflictingCancellation, cancellationToken: token),
            StatusCode.AlreadyExists, "changed cancellation cannot replace established proof");
        await ExpectError(async () => await stock.CancelMarkedSaleAsync(cancellation, cancellationToken: token),
            StatusCode.PermissionDenied, "an unbound register session cannot release a marking reservation");
        var reopen = new PrepareMarkedSaleRequest
        {
            Sale = cancelled.ToSaleRequest(), FiscalDeviceId = shift.DeviceId.ToString(), FiscalShiftId = shift.Id.ToString(),
            Marks = { new RegisterMarkingCode { ProductId = product, DataMatrix = reusable } }
        };
        await ExpectError(async () => await boundStock.PrepareMarkedSaleAsync(reopen, cancellationToken: token),
            StatusCode.FailedPrecondition, "cancelled receipt cannot acquire a fresh authorization");
        var preparation = new PrepareMarkedSaleRequest
        {
            Sale = saved.ToSaleRequest(), FiscalDeviceId = shift.DeviceId.ToString(), FiscalShiftId = shift.Id.ToString(),
            Marks = { new RegisterMarkingCode { ProductId = product, DataMatrix = firstCode },
                new RegisterMarkingCode { ProductId = product, DataMatrix = secondCode } }
        };
        var serverReplay = await boundStock.PrepareMarkedSaleAsync(preparation, cancellationToken: token);
        Require(serverReplay.AuthorizationId == saved.Marking!.Id.ToString() && emulator.Calls == calls,
            "server replay after a lost response returns the original authorization without rechecking");
        var changed = preparation.Clone();
        changed.FiscalShiftId = NewId();
        await ExpectError(async () => await boundStock.PrepareMarkedSaleAsync(changed, cancellationToken: token),
            StatusCode.AlreadyExists, "authorization replay cannot substitute the fiscal shift");
        await ExpectError(async () => await stock.PrepareMarkedSaleAsync(preparation, cancellationToken: token),
            StatusCode.PermissionDenied, "an unbound session cannot authorize a cash receipt");
        var another = preparation.Clone();
        another.Sale.ReceiptId = NewId();
        another.Marks[0].DataMatrix = scan("cancel-overlap");
        another.Marks[1].DataMatrix = scan("cancel-overlap-other");
        var inFlight = boundStock.PrepareMarkedSaleAsync(another, cancellationToken: token).ResponseAsync;
        var arrived = emulator.PendingCheckout.WaitAsync(token);
        if (await Task.WhenAny(arrived, inFlight) == inFlight)
        {
            await inFlight;
            throw new InvalidOperationException("The overlapping checkout did not reach TS Piot.");
        }
        try
        {
            var beforeAuthorization = cancellation.Clone();
            beforeAuthorization.ReceiptId = another.Sale.ReceiptId;
            beforeAuthorization.AuthorizationId = "";
            Require((await boundStock.CancelMarkedSaleAsync(beforeAuthorization, cancellationToken: token)).ReceiptId
                == beforeAuthorization.ReceiptId, "cancellation fences a check that has not returned its authorization");
        }
        finally
        {
            emulator.ReleaseCheckout();
        }
        await ExpectError(() => inFlight, StatusCode.FailedPrecondition, "late authorization cannot resurrect a cancelled receipt");

        var accounts = new Accounts.AccountsClient(channel);
        var password = Guid.NewGuid().ToString("N");
        var boundCashier = await new Accounts.AccountsClient(await BenchmarkAccess.AdminAsync(channel, new Uri(checkout.Origin), token))
            .CreateUserAsync(new CreateUserRequest
            {
                Login = $"cancel-{Guid.NewGuid():N}"[..25], Password = password, Roles = { "cashier" }
            }, cancellationToken: token);
        using var cashierKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var otherCashier = await accounts.LoginAsync(new LoginRequest
        {
            Login = boundCashier.Login, Password = password, RegisterId = saved.RegisterId.ToString(),
            RegisterReceiptPublicKey = ByteString.CopyFrom(cashierKey.ExportSubjectPublicKeyInfo())
        }, cancellationToken: token);
        var otherCashierStock = new Stock.StockClient(BenchmarkAccess.Authorized(channel, otherCashier));
        var foreign = cancellation.Clone();
        foreign.ReceiptId = saved.Id.ToString();
        foreign.AuthorizationId = saved.Marking.Id.ToString();
        await ExpectError(async () => await otherCashierStock.CancelMarkedSaleAsync(foreign, cancellationToken: token),
            StatusCode.PermissionDenied, "another cashier cannot release an active reservation from this register");

        await ExpectError(async () => await checkout.SubmitSaleAsync(saved.ToSaleRequest(), token),
            StatusCode.AlreadyExists, "posting without fiscal proof");
        await checkout.FlushCashSalesAsync(cache, token);
        Require(await Balance() == 3000 && cache.FindFiscalConfirmation(saved.Id) is null,
            "prepared receipt has reserved the packages without posting a stock movement");
        var expiry = StockExpiryScenario.Request(warehouse, product,
            date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        Require((await stock.GetStockExpiryAsync(expiry, cancellationToken: token)) is
            { UndatedQuantityMilli: 1000, EgaisSourceLineHeldQuantityMilli: 0 },
            "expiry view excludes the two marked lot reservations without changing posted quantity");


        await ExpectError(async () => await stock.PostWriteOffAsync(new PostWriteOffRequest
        {
            DocumentId = NewId(), WarehouseId = warehouse, Reason = "competing write-off fixture",
            Lines = { new StockMovementLine { ProductId = product, QuantityMilli = 2000 } }
        }, cancellationToken: token), StatusCode.FailedPrecondition, "another operation cannot spend the reserved stock");
        var competitor = new SaleBasket(cache, checkout.Origin, priceType, date, warehouse);
        await checkout.ScanMarkingCodeAsync(competitor, firstCode, token);
        await ExpectError(async () => await checkout.SaveCashSaleAsync(cache, competitor, warehouse, 1590, fiscal, token),
            StatusCode.FailedPrecondition, "competing receipt cannot reserve the same code");
        competitor.Clear();

        try
        {
            await checkout.FiscalizeCashSalesAsync(cache, new LostMarkedFiscalReply(fiscal), token);
            throw new InvalidOperationException("Expected a lost response after issuing the receipt.");
        }
        catch (IOException)
        {
            Require(cache.FindFiscalConfirmation(saved.Id) is null && await Balance() == 3000,
                "no local confirmation or stock posting when the fiscal reply is lost");
        }
        Require(await checkout.CancelMarkedCashSaleAsync(cache, saved.Id, fiscal, token) == MarkedFiscalCancellation.Fiscalized,
            "device refuses cancellation after issue even if the cash database missed the confirmation");
        var printed = await fiscal.ReadMarkedPositionsAsync(saved.Id, token);
        Require(printed.Select(position => position.DataMatrix).SequenceEqual(new[] { firstCode, secondCode })
            && printed.Sum(position => position.TotalKopecks) == 3180
            && printed.Zip(saved.Lines.Single().MarkingCodes!).All(pair =>
                pair.First.IndustryAuthority == "030" && pair.First.IndustryDocumentDate == "21.11.2023"
                && pair.First.IndustryDocumentNumber == "1944"
                && pair.First.IndustryValue == $"UUID={pair.Second.RequestId}&Time={pair.Second.CheckedAtUnixMilliseconds}"),
            "the fiscal emulator issued one position per pack with the full code and online check details");

        await checkout.FiscalizeCashSalesAsync(cache, fiscal, token);
        var confirmation = cache.FindFiscalConfirmation(saved.Id) ?? throw new InvalidOperationException("Fiscal receipt is missing.");
        Require(confirmation.ShiftId == shift.Id && (await fiscal.ReadXReportAsync(shift.Id, fiscalOperator, token)).SaleCount == 1,
            "retry reconciles the already issued fiscal receipt");
        var final = saved.ToSaleRequest(confirmation);
        var invalid = final.Clone();
        invalid.MarkingConfirmation.Marks[0].RequestId = NewId();
        await ExpectError(async () => await checkout.SubmitSaleAsync(invalid, token),
            StatusCode.FailedPrecondition, "fiscal report may not substitute marking evidence");
        await checkout.FlushCashSalesAsync(cache, token);
        Require(await Balance() == 1000 && cache.ReadCashQueue(checkout.Origin, checkout.User.Id).Pending == 0,
            "one confirmed marked sale posts the original two package movements");
        Require(StockExpiryScenario.Free(await stock.GetStockExpiryAsync(expiry, cancellationToken: token)) == 1000,
            "posting removes the hold; the expiry view does not deduct it again");
        Require((await checkout.SubmitSaleAsync(final, token)).Duplicate && await Balance() == 1000,
            "exact fiscal posting replay is idempotent");
        var postedCancellation = cancellation.Clone();
        postedCancellation.ReceiptId = saved.Id.ToString();
        postedCancellation.AuthorizationId = saved.Marking.Id.ToString();
        await ExpectError(async () => await boundStock.CancelMarkedSaleAsync(postedCancellation, cancellationToken: token),
            StatusCode.FailedPrecondition, "server will not release a posted marked sale");

        await ExpectError(async () => await stock.PostCustomerReturnAsync(new PostStockReturnRequest
        {
            DocumentId = NewId(), OriginalDocumentId = saved.Id.ToString(),
            Lines = { new SaleLine { ProductId = product, QuantityMilli = 1000 } }
        }, cancellationToken: token), StatusCode.FailedPrecondition, "an ordinary return cannot bypass mark handling");

        await VerifyMarkedCashReturnAsync(checkout, channel, cachePath, stock, fiscal, emulator, saved, confirmation,
            firstCode, secondCode, warehouse, priceType, product, date, token);

        async Task<long> Balance() => (await stock.GetBalanceAsync(new GetBalanceRequest
        {
            WarehouseId = warehouse, ProductId = product
        }, cancellationToken: token)).QuantityMilli;
    }

    private static async Task VerifyMarkedCashReturnAsync(RegisterSession checkout, GrpcChannel channel, string cachePath,
        Stock.StockClient stock, CashFiscalEmulator fiscal, PiotEmulator piot, CashReceipt original, FiscalSaleConfirmation originalFiscal,
        string firstCode, string code, string warehouse, string priceType, string product, DateOnly date, CancellationToken token)
    {
        var cache = new StockCache(cachePath);
        var source = cache.FindCashReturnSource(checkout.Origin, original.Id.ToString())
            ?? throw new InvalidOperationException("The original marked receipt is missing.");
        Require(source.Items.Single().AvailableMarkingCodes!.SequenceEqual(new[] { firstCode, code }), "original codes are available for scan");
        await checkout.SyncAsync(cache, warehouse, token);
        Require(cache.Find(checkout.Origin, warehouse, "").Single(row => row.ProductId == product).QuantityMilli == 1000,
            "the register starts with the remaining package from the second lot");
        piot.RecordSale(code);
        var calls = piot.Calls;
        var password = Guid.NewGuid().ToString("N");
        var accounts = new Accounts.AccountsClient(await BenchmarkAccess.AdminAsync(channel, new Uri(checkout.Origin), token));
        var managerUser = await accounts.CreateUserAsync(new CreateUserRequest
        {
            Login = $"refund-{Guid.NewGuid():N}"[..25], Password = password, Roles = { "manager" }
        }, cancellationToken: token);
        using var manager = await RegisterSession.SignInAsync(checkout.Origin, managerUser.Login, password, token);
        CashReturnQuantity[] selecting = [new(product, 1000, MarkingCodes: [code])];
        var id = Guid.CreateVersion7();
        var request = StockCache.ReturnApprovalRequest(id, source, checkout.User.Id, selecting);
        await ExpectError(async () => await checkout.ApproveReturnAsync(request, token), StatusCode.PermissionDenied,
            "the cashier cannot approve a return");
        var missing = request.Clone();
        missing.Receipt.MarkingCodes.Clear();
        await ExpectError(async () => await manager.ApproveReturnAsync(missing, token), StatusCode.FailedPrecondition,
            "removing the code cannot bypass marked returns");
        var substituted = request.Clone();
        substituted.Receipt.MarkingCodes[0].DataMatrix = code.Replace("93TEST", "93EDIT", StringComparison.Ordinal);
        await ExpectError(async () => await manager.ApproveReturnAsync(substituted, token), StatusCode.FailedPrecondition,
            "the return must match the complete original scan");
        var duplicate = request.Clone();
        duplicate.Receipt.MarkingCodes.Add(duplicate.Receipt.MarkingCodes[0].Clone());
        await ExpectError(async () => await manager.ApproveReturnAsync(duplicate, token), StatusCode.InvalidArgument,
            "repeated code");
        var altered = request.Clone();
        altered.Receipt.TotalKopecks++;
        await ExpectError(async () => await manager.ApproveReturnAsync(altered, token), StatusCode.FailedPrecondition,
            "refund prices come from the original receipt");
        var approval = await manager.ApproveReturnAsync(request, token);
        var competing = StockCache.ReturnApprovalRequest(Guid.CreateVersion7(), source, checkout.User.Id,
            [new CashReturnQuantity(product, 1000, MarkingCodes: [firstCode])]);
        await ExpectError(async () => await manager.ApproveReturnAsync(competing, token), StatusCode.FailedPrecondition,
            "another selection cannot replace a pending fiscal return");
        var restarted = request.Clone();
        restarted.Receipt.ReceiptId = NewId();
        Require(approval.Equals(await manager.ApproveReturnAsync(request, token))
            && approval.Equals(await manager.ApproveReturnAsync(restarted, token)),
            "exact approval replay and a reconstructed draft recover the same fiscal operation");

        var refund = await cache.SaveCashReturnAsync(id, original.Id, checkout.Origin, checkout.User, selecting, approval, fiscal,
            token, checkout);
        await ExpectError(async () => await checkout.SubmitReturnAsync(refund.ToReturnRequest(approval.Id), token),
            StatusCode.InvalidArgument, "posting requires the fiscal return");
        await checkout.FlushCashSalesAsync(cache, token);
        Require((await Balance()).QuantityMilli == 1000 && cache.FindPendingRefundPayout(checkout.Origin, checkout.User.Id) is null,
            "an approval alone changes neither stock nor payout");
        try
        {
            await checkout.FiscalizeCashSalesAsync(cache, new LostMarkedFiscalReply(fiscal), token);
            throw new InvalidOperationException("Expected a lost marked return reply.");
        }
        catch (IOException)
        {
            Require(cache.FindFiscalConfirmation(id) is null && (await Balance()).QuantityMilli == 1000,
                "loss of reply cannot make an unconfirmed refund payable or post stock");
        }

        cache = new StockCache(cachePath);
        await checkout.FiscalizeCashSalesAsync(cache, fiscal, token);
        var fiscalReturn = cache.FindFiscalConfirmation(id) ?? throw new InvalidOperationException("The fiscal return is missing.");
        var report = await fiscal.ReadXReportAsync(fiscalReturn.ShiftId!.Value,
            new FiscalOperator(Guid.Parse(checkout.User.Id), checkout.User.Login), token);
        var position = (await fiscal.ReadMarkedPositionsAsync(id, token)).Single();
        Require(fiscalReturn.OriginalReceiptId == original.Id && report.Returns?.Count == 1
            && position.DataMatrix == code && position.TotalKopecks == refund.TotalKopecks && position.IndustryValue.Length == 0
            && piot.Calls == calls, "the fiscal return is issued once with the selected code and without reusing sale verification");
        var wrongDevice = refund.ToReturnRequest(approval.Id, fiscalReturn);
        wrongDevice.MarkingFiscal.FiscalDeviceId = NewId();
        await ExpectError(async () => await checkout.SubmitReturnAsync(wrongDevice, token), StatusCode.FailedPrecondition,
            "the fiscal return must come from the original fiscal device");
        var wrongNumber = refund.ToReturnRequest(approval.Id, fiscalReturn);
        wrongNumber.MarkingFiscal.FiscalDocumentNumber = originalFiscal.DocumentNumber;
        await ExpectError(async () => await checkout.SubmitReturnAsync(wrongNumber, token), StatusCode.FailedPrecondition,
            "the original fiscal document cannot prove a return");
        Require(cache.FindPendingRefundPayout(checkout.Origin, checkout.User.Id)?.Id == id,
            "confirmed fiscal return offers the cash payout");
        cache.ConfirmRefundPayout(id, checkout.Origin, checkout.User.Id);
        await checkout.FlushCashSalesAsync(cache, token);
        var balance = await Balance();
        Require(balance.QuantityMilli == 2000 && balance.Lots.Count == 1
            && balance.Lots[0] is { UnitCostKopecks: 200, QuantityMilli: 2000 },
            "the second pack credits its own lot and leaves the first lot exhausted");
        await checkout.SyncAsync(cache, warehouse, token);
        Require(cache.Find(checkout.Origin, warehouse, "").Single(row => row.ProductId == product).QuantityMilli == 2000
            && cache.FindCashReturnSource(checkout.Origin, original.Id.ToString())?.Items.Single().AvailableMarkingCodes!
                .SequenceEqual(new[] { firstCode }) == true,
            "the selected warehouse receives its updated balance and the returned code is removed from the original selection");
        Require((await checkout.SubmitReturnAsync(refund.ToReturnRequest(approval.Id, fiscalReturn), token)).Duplicate
            && (await Balance()).QuantityMilli == 2000, "replaying a fiscal refund does not credit the original lot twice");
        await ExpectError(async () => await manager.ApproveReturnAsync(restarted, token), StatusCode.FailedPrecondition,
            "a returned code from the original receipt cannot be returned again");

        var resale = new SaleBasket(cache, checkout.Origin, priceType, date, warehouse);
        Require((await checkout.ScanMarkingCodeAsync(resale, code, token)).RejectionReason == "sold",
            "resale waits until the external marking system accepts the return");
        piot.RecordReturn(code);
        Require((await checkout.ScanMarkingCodeAsync(resale, code, token)).Line is not null,
            "the returned pack can be scanned after an external confirmation");
        await checkout.SaveCashSaleAsync(cache, resale, warehouse, 1590, fiscal, token);
        await checkout.FiscalizeCashSalesAsync(cache, fiscal, token);
        await checkout.FlushCashSalesAsync(cache, token);
        Require((await Balance()).QuantityMilli == 1000, "a newly verified resale consumes the returned unit just once");

        async Task<GetBalanceReply> Balance() => await stock.GetBalanceAsync(new GetBalanceRequest
        {
            WarehouseId = warehouse, ProductId = product
        }, cancellationToken: token);
    }

    private sealed class InterruptAfterMarkedCancellation(CashFiscalEmulator device, CancellationTokenSource shutdown) : IMarkingFiscalDevice
    {
        public async Task<MarkedFiscalCancellation> CancelMarkedReceiptAsync(Guid receiptId, Guid deviceId, Guid shiftId, CancellationToken token)
        {
            var result = await device.CancelMarkedReceiptAsync(receiptId, deviceId, shiftId, token);
            shutdown.Cancel();
            return result;
        }

        public Task<FiscalSaleConfirmation> FiscalizeSaleAsync(CashReceipt receipt, CancellationToken token) => throw new NotSupportedException();
        public Task<FiscalDeviceStatus> ReadStatusAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<FiscalShift?> GetOpenShiftAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<FiscalShift> OpenShiftAsync(Guid operationId, FiscalOperator actor, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<FiscalShiftReport> ReadXReportAsync(Guid shiftId, FiscalOperator actor, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<FiscalShiftReport> CloseShiftAsync(Guid shiftId, FiscalOperator actor, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<FiscalShiftReport> ReadLastZReportAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<FiscalCashMovement> MoveCashAsync(Guid operationId, Guid shiftId, FiscalOperator actor, FiscalCashMovementKind kind,
            long amountKopecks, CancellationToken token) => throw new NotSupportedException();
        public Task<FiscalCashMovement?> ReadLastCashMovementAsync(CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class LostMarkedFiscalReply(CashFiscalEmulator emulator) : ICashFiscalDevice
    {
        public async Task<FiscalSaleConfirmation> FiscalizeSaleAsync(CashReceipt receipt, CancellationToken token)
        {
            await emulator.FiscalizeSaleAsync(receipt, token);
            throw new IOException("Synthetic lost marked fiscal reply.");
        }
    }

    private static string NewId() => Guid.CreateVersion7().ToString();

    private static string Gtin(AddReferenceRequest product) => product.Barcode.PadLeft(14, '0');

    private static AddReferenceRequest Reference(string name) =>
        new() { Id = NewId(), Name = name, SourceSystem = "marking_fixture", SourceId = NewId() };

    private static CheckMarkingCodesRequest Request(params MarkingCode[] codes) => new() { Codes = { codes } };

    private static async Task ExpectError(Func<Task> action, StatusCode expected, string scenario)
    {
        try
        {
            await action();
        }
        catch (RpcException exception) when (exception.StatusCode == expected)
        {
            return;
        }

        throw new InvalidOperationException($"Expected {expected} for {scenario}.");
    }

    private static async Task ExpectBasketError(Func<Task> action, BasketError expected)
    {
        try
        {
            await action();
        }
        catch (BasketException exception) when (exception.Error == expected)
        {
            return;
        }

        throw new InvalidOperationException($"Expected basket error {expected}.");
    }

    private static async Task ExpectPaymentBlock(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (CashPaymentException exception) when (exception.Error == CashPaymentError.MarkingVerificationRequired)
        {
            return;
        }

        throw new InvalidOperationException("Expected checkout to block payment for the marked basket.");
    }

    private static void Require(bool condition, string description)
    {
        if (!condition)
        {
            throw new InvalidOperationException(description);
        }
    }
}

using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Audit.V1;
using Retail.Inventory.V1;
using Retail.Register;

internal static partial class MarkingCheckScenario
{
    internal static async Task RunLegacyAgeLabAsync(Uri address, int piotPort)
    {
        if (Environment.GetEnvironmentVariable("KKM_MARKED_AGE_LIVE") != "disposable-loopback"
            || address.Scheme != "http" || address.Host != "127.0.0.1" || address.AbsolutePath != "/"
            || address.Query.Length != 0 || address.Fragment.Length != 0 || address.UserInfo.Length != 0
            || piotPort == address.Port)
        {
            throw new ArgumentException("Opt-in lab: use an isolated loopback server and a separate local TS Piot port.");
        }

        using var limit = ScenarioBudget.Start(45);
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var stock = new Stock.StockClient(admin);
        var commercial = new Commercial.CommercialClient(admin);
        var audit = new AuditJournal.AuditJournalClient(admin);
        var product = Reference("Legacy age marking fixture");
        product.Barcode = DemoCatalog.BarcodeFor(RandomNumberGenerator.GetInt32(1, 1_000_000_000));
        const int group = 8; // This lab's synthetic age rule, not a rule for a real product group.
        var piot = new PiotEmulator(new Dictionary<string, int> { [Gtin(product)] = group });
        await using var mock = piot.CreateHost(piotPort);
        await mock.StartAsync(token);

        var unit = await stock.AddMeasurementUnitAsync(new AddMeasurementUnitRequest
        {
            Id = NewId(), Name = "Legacy age fixture unit", Symbol = "шт.", SourceSystem = product.SourceSystem, SourceId = NewId()
        }, cancellationToken: token);
        await stock.AddProductAsync(product, cancellationToken: token);
        var warehouse = Reference("Legacy age fixture warehouse");
        await stock.AddWarehouseAsync(warehouse, cancellationToken: token);
        // Historical untraced stock, predating assignment of the marking group on the legacy server.
        await stock.PostReceiptAsync(new PostReceiptRequest
        {
            DocumentId = NewId(), WarehouseId = warehouse.Id,
            Lines = { new ReceiptLine { ProductId = product.Id, QuantityMilli = 2000, UnitCostKopecks = 100 } }
        }, cancellationToken: token);

        await stock.ConfigureProductAsync(new ConfigureProductRequest
        {
            ProductId = product.Id, MarkingGroupId = group,
            Profile = new ProductProfile { UnitId = unit.Id, QuantityKind = ProductQuantityKind.Piece }
        }, cancellationToken: token);

        var retail = Reference("Legacy age fixture price type");
        await commercial.AddPriceTypeAsync(retail, cancellationToken: token);
        var vat = new VatRate
        {
            Id = NewId(), Code = $"age-mark-{Guid.NewGuid():N}", Name = "Legacy age fixture VAT",
            SourceSystem = product.SourceSystem, SourceId = NewId(), Treatment = VatTreatment.Rate, EffectiveFrom = "2000-01-01"
        };
        await commercial.AddVatRateAsync(vat, cancellationToken: token);
        await commercial.SetProductPriceAsync(new ProductPrice
        {
            Id = NewId(), ProductId = product.Id, PriceTypeId = retail.Id, VatCode = vat.Code, IncludesVat = true,
            AmountKopecks = 1590, SourceSystem = product.SourceSystem, SourceId = NewId(), EffectiveFrom = "2000-01-01"
        }, cancellationToken: token);

        var login = Environment.GetEnvironmentVariable("RetailAdmin__Login")!;
        var password = Environment.GetEnvironmentVariable("RetailAdmin__Password")!;
        var directory = Directory.CreateTempSubdirectory("retail-legacy-age-marking-");
        try
        {
            var cache = new StockCache(Path.Combine(directory.FullName, "stock-cache.db"), [group]);
            using var checkout = await RegisterSession.SignInRegisterAsync(address.AbsoluteUri, login, password, cache, token);
            await checkout.SyncCatalogAsync(cache, token);
            var device = new CashFiscalEmulator(Path.Combine(directory.FullName, "fiscal.db"));
            var cashier = new FiscalOperator(Guid.Parse(checkout.User.Id), checkout.User.Login);
            var shift = await device.OpenShiftAsync(Guid.CreateVersion7(), cashier, token);
            var prior = await audit.VerifyChainAsync(new VerifyChainRequest(), cancellationToken: token);
            Require(prior.Valid, "legacy lab begins with a valid audit chain");

            var basket = new SaleBasket(cache, checkout.Origin, retail.Id, DateOnly.FromDateTime(DateTime.UtcNow), warehouse.Id);
            var code = PiotEmulator.Scan(Gtin(product), "legacy-age-evidence-test");
            Require((await checkout.ScanMarkingCodeAsync(basket, code, token)).Line is not null && basket.RequiresAgeCheck,
                "the local age rule applies to this synthetic marked pack");
            try
            {
                await checkout.SaveCashSaleAsync(cache, basket, warehouse.Id, 1590, device, token);
                throw new InvalidOperationException("The age rule should prevent payment.");
            }
            catch (CashPaymentException error) when (error.Error == CashPaymentError.AgeVerificationRequired)
            {
                Require(cache.FindCashReceipt(basket.ReceiptId) is null && await Balance() == 2000,
                    "no sale or inventory change before age approval");
            }

            var verified = basket.CheckAgeDocument(checkout.User, adult: true);
            var saved = await checkout.SaveCashSaleAsync(cache, basket, warehouse.Id, 1590, device, token);
            Require(saved.Marking is not null && saved.AgeVerification == verified && await Balance() == 2000,
                "cashier checkout preserves age approval and reserves without posting stock");
            var preparation = new PrepareMarkedSaleRequest
            {
                Sale = saved.ToSaleRequest(), FiscalDeviceId = shift.DeviceId.ToString(), FiscalShiftId = shift.Id.ToString(),
                Marks = { new RegisterMarkingCode { ProductId = product.Id, DataMatrix = code } }
            };
            var evidence = preparation.Sale.AgeEvidence;
            Require(evidence is not null && evidence.AttemptId == verified.AttemptId.ToString()
                && evidence.Method == RegisterAgeMethod.Document
                && evidence.CheckedAtUnixMs == verified.CheckedAt.ToUnixTimeMilliseconds(),
                "optional age evidence belongs to the sale sent for authorization");

            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var bound = await new Accounts.AccountsClient(channel).LoginAsync(new LoginRequest
            {
                Login = login, Password = password, RegisterId = saved.RegisterId.ToString(),
                RegisterReceiptPublicKey = ByteString.CopyFrom(key.ExportSubjectPublicKeyInfo())
            }, cancellationToken: token);
            var boundStock = new Stock.StockClient(BenchmarkAccess.Authorized(channel, bound));
            var beforeReplay = piot.Calls;
            var repeatedPreparation = await boundStock.PrepareMarkedSaleAsync(preparation, cancellationToken: token);
            Require(repeatedPreparation.AuthorizationId == saved.Marking!.Id.ToString() && piot.Calls == beforeReplay,
                "the exact older-server prepare replay returns the persisted reservation without a fresh check");
            var changedPreparation = preparation.Clone();
            changedPreparation.Sale.AgeEvidence.AttemptId = NewId();
            await ExpectError(async () => await boundStock.PrepareMarkedSaleAsync(changedPreparation, cancellationToken: token),
                StatusCode.AlreadyExists, "changing only age evidence cannot replace prepared bytes");

            await checkout.FiscalizeCashSalesAsync(cache, device, token);
            var confirmation = cache.FindFiscalConfirmation(saved.Id)
                ?? throw new InvalidOperationException("Synthetic fiscal confirmation is missing.");
            var final = saved.ToSaleRequest(confirmation);
            Require(final.AgeEvidence.Equals(evidence) && final.MarkingConfirmation is not null,
                "the fiscal completion carries exactly the same optional age evidence as preparation");

            var changedFinal = final.Clone();
            changedFinal.AgeEvidence.AttemptId = NewId();
            await ExpectError(async () => await checkout.SubmitSaleAsync(changedFinal, token),
                StatusCode.FailedPrecondition, "changing only age evidence cannot complete the reserved sale");
            Require(await Balance() == 2000, "the failed completion neither posts stock nor consumes the valid reservation");

            var posted = await checkout.SubmitSaleAsync(final, token);
            Require(!posted.Duplicate && posted.DocumentId == saved.Id.ToString() && posted.JournalSequence > 0,
                "the exact older-server completion posts the original marked receipt once");
            await checkout.FlushCashSalesAsync(cache, token);
            var replay = await checkout.SubmitSaleAsync(final, token);
            Require(replay.Duplicate && replay.DocumentId == posted.DocumentId && replay.JournalSequence == posted.JournalSequence
                && await Balance() == 1000 && cache.ReadCashQueue(checkout.Origin, checkout.User.Id).Pending == 0
                && (await device.ReadXReportAsync(shift.Id, cashier, token)).SaleCount == 1,
                "both exact replays keep one journal entry, one stock deduction and one issued fiscal document");

            var auditPage = await audit.ListEntriesAsync(new ListEntriesRequest
            {
                AfterPosition = prior.CheckedEntries, PageSize = 100
            }, cancellationToken: token);
            var entries = auditPage.Entries.Where(entry => entry.SubjectId == posted.DocumentId).ToArray();
            Require(entries.Select(entry => entry.Action).SequenceEqual(
                new[] { "register.marked_sale_prepared", "inventory.sale_posted", "event.appended" })
                && entries.All(entry => entry.ActorId == checkout.User.Id)
                && (await audit.VerifyChainAsync(new VerifyChainRequest(), cancellationToken: token)).Valid,
                "one preparation/posting by the cashier with no new server-side age audit on the legacy server");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
        Console.WriteLine("Legacy marked age lab passed: exact age evidence in Prepare/Submit, changed evidence refused, one durable posting and no legacy server age-audit event.");

        async Task<long> Balance() => (await stock.GetBalanceAsync(new GetBalanceRequest
        {
            WarehouseId = warehouse.Id, ProductId = product.Id
        }, cancellationToken: token)).QuantityMilli;
    }
}

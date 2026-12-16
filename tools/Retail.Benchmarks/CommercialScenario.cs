using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Audit.V1;
using Retail.Inventory.V1;

internal static class CommercialScenario
{
    public static async Task RunAsync(Uri address)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var stock = new Stock.StockClient(admin);
        var commercial = new Commercial.CommercialClient(admin);
        var audit = new AuditJournal.AuditJournalClient(admin);
        var before = await audit.VerifyChainAsync(new VerifyChainRequest(), cancellationToken: token);
        Require(before.Valid, "existing audit chain");

        var supplier = Party("Поставщик", true, false);
        var customer = Party("Покупатель", false, true);
        var both = Party("Поставщик и покупатель", true, true);
        await commercial.AddCounterpartyAsync(supplier, cancellationToken: token);
        await commercial.AddCounterpartyAsync(customer, cancellationToken: token);
        await commercial.AddCounterpartyAsync(both, cancellationToken: token);
        Require((await commercial.AddCounterpartyAsync(supplier, cancellationToken: token)).Duplicate, "counterparty replay");
        var supplierList = await commercial.ListCounterpartiesAsync(
            new ListCounterpartiesRequest { Role = CounterpartyRole.Supplier }, cancellationToken: token);
        Require(supplierList.Counterparties.Any(item => item.Id == supplier.Id && item.SourceId == supplier.SourceId)
            && supplierList.Counterparties.Any(item => item.Id == both.Id) && supplierList.Counterparties.All(item => item.Id != customer.Id),
            "supplier filter and source keys");

        var warehouse = Reference("Склад цен");
        var product = Reference("Товар с ценой");
        await stock.AddWarehouseAsync(warehouse, cancellationToken: token);
        await stock.AddProductAsync(product, cancellationToken: token);
        var receipt = new PostReceiptRequest
        {
            DocumentId = NewId(), WarehouseId = warehouse.Id, SupplierId = customer.Id,
            Lines = { new ReceiptLine { ProductId = product.Id, QuantityMilli = 4000, UnitCostKopecks = 10000 } }
        };
        await ExpectErrorAsync(stock.PostReceiptAsync(receipt, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
        receipt.SupplierId = supplier.Id;
        await stock.PostReceiptAsync(receipt, cancellationToken: token);
        Require((await PartyForAsync(receipt.DocumentId)).Counterparty.Id == supplier.Id, "supplier recorded on receipt");
        var sale = new PostSaleRequest
        {
            DocumentId = NewId(), WarehouseId = warehouse.Id, CustomerId = NewId(),
            Lines = { new SaleLine { ProductId = product.Id, QuantityMilli = 1000 } }
        };
        await ExpectErrorAsync(stock.PostSaleAsync(sale, cancellationToken: token).ResponseAsync, StatusCode.NotFound);
        sale.CustomerId = customer.Id;
        await stock.PostSaleAsync(sale, cancellationToken: token);
        Require((await PartyForAsync(sale.DocumentId)).Counterparty.Id == customer.Id, "customer recorded on sale");
        var reverse = new ReverseDocumentRequest { DocumentId = NewId(), ReversesDocumentId = sale.DocumentId };
        await stock.ReverseDocumentAsync(reverse, cancellationToken: token);
        Require((await PartyForAsync(reverse.DocumentId)).Counterparty.Id == customer.Id, "counterparty of reversal");
        var anonymousSale = sale.Clone();
        anonymousSale.DocumentId = NewId();
        anonymousSale.CustomerId = "";
        await stock.PostSaleAsync(anonymousSale, cancellationToken: token);
        Require((await PartyForAsync(anonymousSale.DocumentId)).Counterparty is null, "sale without an identified customer");

        var retail = Reference("Розничная цена");
        var purchase = Reference("Закупочная цена");
        await commercial.AddPriceTypeAsync(retail, cancellationToken: token);
        await commercial.AddPriceTypeAsync(purchase, cancellationToken: token);
        Require((await commercial.AddPriceTypeAsync(retail, cancellationToken: token)).Duplicate, "price type replay");
        var testCode = "test-" + Guid.NewGuid().ToString("N")[..12];
        var firstRate = Rate(testCode, "2031-01-01", VatTreatment.Rate, 0);
        var laterRate = Rate(testCode, "2031-02-01", VatTreatment.Rate, 1234);
        var withoutVat = Rate(testCode + "-none", "2031-01-01", VatTreatment.WithoutVat, 0);
        await commercial.AddVatRateAsync(firstRate, cancellationToken: token);
        await commercial.AddVatRateAsync(laterRate, cancellationToken: token);
        await commercial.AddVatRateAsync(withoutVat, cancellationToken: token);
        Require((await commercial.AddVatRateAsync(laterRate, cancellationToken: token)).Duplicate, "rate version replay");
        var conflict = laterRate.Clone();
        conflict.Id = NewId();
        conflict.SourceId = NewId();
        await ExpectErrorAsync(commercial.AddVatRateAsync(conflict, cancellationToken: token).ResponseAsync,
            StatusCode.AlreadyExists);

        var january = Price(product.Id, retail.Id, testCode, "2030-12-31", 34999, true);
        await ExpectErrorAsync(commercial.SetProductPriceAsync(january, cancellationToken: token).ResponseAsync,
            StatusCode.FailedPrecondition);
        january.EffectiveFrom = "2031-01-15";
        await commercial.SetProductPriceAsync(january, cancellationToken: token);
        Require((await commercial.SetProductPriceAsync(january, cancellationToken: token)).Duplicate, "price replay");
        var march = Price(product.Id, retail.Id, testCode, "2031-03-01", 41900, true);
        var net = Price(product.Id, purchase.Id, withoutVat.Code, "2031-01-15", 19800, false);
        await commercial.SetProductPriceAsync(march, cancellationToken: token);
        await commercial.SetProductPriceAsync(net, cancellationToken: token);
        var changed = january.Clone();
        changed.AmountKopecks++;
        await ExpectErrorAsync(commercial.SetProductPriceAsync(changed, cancellationToken: token).ResponseAsync,
            StatusCode.AlreadyExists);
        await ExpectErrorAsync(commercial.GetProductPriceAsync(Quote(product.Id, retail.Id, "2031-01-14"),
            cancellationToken: token).ResponseAsync, StatusCode.NotFound);

        var login = "commercial-" + Guid.NewGuid().ToString("N")[..12];
        var password = Guid.NewGuid().ToString("N");
        await new Accounts.AccountsClient(admin).CreateUserAsync(new CreateUserRequest
        {
            Login = login, Password = password, Roles = { "cashier" }
        }, cancellationToken: token);
        var session = await BenchmarkAccess.LoginAsync(channel, address, login, password, token);
        var cashier = new Commercial.CommercialClient(BenchmarkAccess.Authorized(channel, session));
        await ExpectErrorAsync(cashier.ListCounterpartiesAsync(new ListCounterpartiesRequest(), cancellationToken: token)
            .ResponseAsync, StatusCode.PermissionDenied);
        await ExpectErrorAsync(cashier.SetProductPriceAsync(january, cancellationToken: token).ResponseAsync,
            StatusCode.PermissionDenied);
        var dayOne = await cashier.GetProductPriceAsync(Quote(product.Id, retail.Id, "2031-01-15"), cancellationToken: token);
        var dayAfterTaxChange = await cashier.GetProductPriceAsync(Quote(product.Id, retail.Id, "2031-02-01"),
            cancellationToken: token);
        var dayAfterPriceChange = await cashier.GetProductPriceAsync(Quote(product.Id, retail.Id, "2031-03-01"),
            cancellationToken: token);
        var purchaseQuote = await cashier.GetProductPriceAsync(Quote(product.Id, purchase.Id, "2031-01-15"),
            cancellationToken: token);
        Require(dayOne.Price.Equals(january) && dayOne.VatRate.Id == firstRate.Id && dayOne.VatRate.Treatment == VatTreatment.Rate,
            "effective price and zero rate");
        Require(dayAfterTaxChange.Price.Equals(january) && dayAfterTaxChange.VatRate.Equals(laterRate),
            "rate can change independently of price");
        Require(dayAfterPriceChange.Price.Equals(march) && dayAfterPriceChange.VatRate.Id == laterRate.Id, "new price date");
        Require(purchaseQuote.Price.Equals(net) && purchaseQuote.VatRate.Treatment == VatTreatment.WithoutVat,
            "separate price type and distinct without-VAT treatment");
        Require((await cashier.ListVatRatesAsync(new ListVatRatesRequest { Code = testCode }, cancellationToken: token)).Rates.Count == 2,
            "rate code history");
        Require((await cashier.ListPriceTypesAsync(new ListPriceTypesRequest(), cancellationToken: token)).PriceTypes
            .Any(type => type.Id == retail.Id && type.SourceId == retail.SourceId), "price type source key");
        var entries = await audit.ListEntriesAsync(new ListEntriesRequest { AfterPosition = before.CheckedEntries },
            cancellationToken: token);
        Require(entries.Entries.Count(item => item.Action == "inventory.product_price_set" && item.SubjectId == january.Id) == 1
            && entries.Entries.Count(item => item.Action == "inventory.vat_rate_added" && item.SubjectId == laterRate.Id) == 1,
            "commercial operations audited once");
        Console.WriteLine("Commercial checks passed: counterparties, document links, dated prices and VAT rates, permissions and audit.");

        Task<GetDocumentCounterpartyReply> PartyForAsync(string id) =>
            stock.GetDocumentCounterpartyAsync(new GetDocumentCounterpartyRequest { DocumentId = id },
                cancellationToken: token).ResponseAsync;
    }

    private static AddCounterpartyRequest Party(string name, bool supplier, bool customer) =>
        new() { Id = NewId(), Name = name, SourceSystem = "commercial_test", SourceId = NewId(), Supplier = supplier, Customer = customer };

    private static AddReferenceRequest Reference(string name) =>
        new() { Id = NewId(), Name = name, SourceSystem = "commercial_test", SourceId = NewId() };

    private static VatRate Rate(string code, string date, VatTreatment treatment, int basisPoints) =>
        new() { Id = NewId(), Code = code, Name = "Тестовая ставка", SourceSystem = "commercial_test", SourceId = NewId(),
            EffectiveFrom = date, Treatment = treatment, RateBasisPoints = basisPoints };

    private static ProductPrice Price(string product, string type, string code, string date, long amount, bool includesVat) =>
        new() { Id = NewId(), ProductId = product, PriceTypeId = type, VatCode = code, EffectiveFrom = date, AmountKopecks = amount,
            SourceSystem = "commercial_test", SourceId = NewId(), IncludesVat = includesVat };

    private static GetProductPriceRequest Quote(string product, string type, string date) =>
        new() { ProductId = product, PriceTypeId = type, AsOf = date };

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

    private static void Require(bool condition, string description)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Commercial check failed: {description}.");
        }
    }
}

using System.Diagnostics;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Inventory.V1;
using Retail.Register;

internal static class InventoryLoad
{
    private const int PageSize = 200;
    private const int WarmDocuments = 20;
    private const string Source = "load_fixture";
    private const string RateStart = "2030-01-01";

    public static async Task RunAsync(Uri address, int productCount, int documentCount, int workers)
    {
        using var channel = GrpcChannel.ForAddress(address);
        using var loginDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var admin = await BenchmarkAccess.AdminAsync(channel, address, loginDeadline.Token);
        var stock = new Stock.StockClient(admin);
        var commercial = new Commercial.CommercialClient(admin);
        var accounts = new Accounts.AccountsClient(admin);
        Require((await stock.SyncCatalogAsync(new SyncCatalogRequest(), deadline: Deadline())).Changes.Count == 0,
            "start with an empty benchmark catalog");
        var login = "load-" + Guid.NewGuid().ToString("N")[..16];
        var password = Guid.NewGuid().ToString("N");
        await accounts.CreateUserAsync(new CreateUserRequest
        {
            Login = login, Password = password, Roles = { "cashier" }
        }, deadline: Deadline());
        var cashierSession = await BenchmarkAccess.LoginAsync(channel, address, login, password, loginDeadline.Token);
        var cashier = new Stock.StockClient(BenchmarkAccess.Authorized(channel, cashierSession));
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = workers };

        var products = Enumerable.Range(1, productCount)
            .Select(index => Reference($"Benchmark product {index}", DemoCatalog.BarcodeFor(index))).ToArray();
        await SeedProductsAsync(stock, products, parallel);
        var unit = Reference("Benchmark piece");
        var priceType = Reference("Benchmark retail price");
        var vat = Reference("Benchmark VAT");
        await stock.AddMeasurementUnitAsync(new AddMeasurementUnitRequest
        {
            Id = unit.Id, Name = unit.Name, SourceId = unit.SourceId, SourceSystem = Source, Symbol = "pc"
        }, deadline: Deadline());
        await commercial.AddPriceTypeAsync(priceType, deadline: Deadline());
        await commercial.AddVatRateAsync(new VatRate
        {
            Id = vat.Id, Name = vat.Name, SourceId = vat.SourceId, SourceSystem = Source, Code = "LOAD",
            Treatment = VatTreatment.Rate, RateBasisPoints = 1000, EffectiveFrom = RateStart
        }, deadline: Deadline());
        var changedProducts = products.Take(1000).ToArray();
        var prices = changedProducts.Select(product => new ProductPrice
        {
            Id = NewId(), ProductId = product.Id, PriceTypeId = priceType.Id, SourceId = product.Id,
            SourceSystem = Source, AmountKopecks = 25000, VatCode = "LOAD", IncludesVat = true, EffectiveFrom = RateStart
        }).ToArray();
        await Parallel.ForEachAsync(prices, parallel, async (price, token) =>
        {
            await commercial.SetProductPriceAsync(price, deadline: Deadline(), cancellationToken: token);
        });

        await MeasureDocumentsAsync(stock, cashier, products, documentCount, parallel);

        var initialKeys = new HashSet<(CatalogChange.EntityOneofCase Entity, string Key)>();
        foreach (var product in products)
        {
            initialKeys.Add((CatalogChange.EntityOneofCase.Product, product.Id));
            initialKeys.Add((CatalogChange.EntityOneofCase.Barcode, product.Barcode));
        }
        foreach (var price in prices)
        {
            initialKeys.Add((CatalogChange.EntityOneofCase.Price, price.Id));
        }
        initialKeys.Add((CatalogChange.EntityOneofCase.Unit, unit.Id));
        initialKeys.Add((CatalogChange.EntityOneofCase.PriceType, priceType.Id));
        initialKeys.Add((CatalogChange.EntityOneofCase.VatRate, vat.Id));
        await cashier.SyncCatalogAsync(new SyncCatalogRequest { PageSize = PageSize }, deadline: Deadline());
        var initial = await MeasureCatalogAsync(cashier, "Initial catalog", new SyncCatalogRequest { PageSize = PageSize },
            initialKeys, workers);
        await Parallel.ForEachAsync(changedProducts, parallel, async (product, token) =>
        {
            await stock.ConfigureProductAsync(new ConfigureProductRequest
            {
                ProductId = product.Id, Profile = new ProductProfile { UnitId = unit.Id, QuantityKind = ProductQuantityKind.Piece }
            }, deadline: Deadline(), cancellationToken: token);
        });
        var deltaKeys = changedProducts.Select(product => (CatalogChange.EntityOneofCase.Product, product.Id)).ToHashSet();
        var last = await MeasureCatalogAsync(cashier, "Catalog delta", initial, deltaKeys, workers, unit.Id);
        var empty = await cashier.SyncCatalogAsync(last, deadline: Deadline());
        Require(!empty.ResetRequired && !empty.HasMore && empty.Changes.Count == 0 && empty.NextRevision == last.AfterRevision,
            "empty delta at the confirmed head");
        Console.WriteLine("All expected stock balances, catalog records and cursors matched.");
    }

    private static async Task SeedProductsAsync(Stock.StockClient stock, AddReferenceRequest[] products, ParallelOptions parallel)
    {
        var seeded = 0;
        await Parallel.ForEachAsync(products, parallel, async (product, token) =>
        {
            var result = await stock.AddProductAsync(product, deadline: Deadline(), cancellationToken: token);
            Require(!result.Duplicate && result.Id == product.Id, "each seed product is new");
            var completed = Interlocked.Increment(ref seeded);
            if (completed % 10000 == 0 || completed == products.Length)
            {
                Console.WriteLine($"Seeded {completed}/{products.Length} products.");
            }
        });
    }

    private static async Task MeasureDocumentsAsync(Stock.StockClient stock, Stock.StockClient cashier,
        AddReferenceRequest[] products, int documents, ParallelOptions parallel)
    {
        const long opening = 10000;
        const long quantity = 2000;
        var groups = products.Take(100).Chunk(Math.Min(10, products.Length)).ToArray();
        var warehouse = Reference("Benchmark warehouse");
        var registerId = NewId();
        await stock.AddWarehouseAsync(warehouse, deadline: Deadline());
        for (var index = 0; index < groups.Length; index++)
        {
            await PostReceiptAsync(index, opening, CancellationToken.None);
        }
        for (var index = 0; index < WarmDocuments; index++)
        {
            await PostReceiptAsync(index, quantity, CancellationToken.None);
            await PostSaleAsync(index, CancellationToken.None);
        }

        await MeasureAsync("Receipts", (index, token) => PostReceiptAsync(index, quantity, token));
        await MeasureAsync("Register sales", PostSaleAsync);
        var balances = await cashier.SyncStockAsync(new SyncStockRequest
        {
            WarehouseId = warehouse.Id, PageSize = PageSize
        }, deadline: Deadline());
        var stocked = groups.SelectMany(group => group.Select(product => product.Id)).ToHashSet();
        Require(!balances.ResetRequired && !balances.HasMore && balances.Items.Count == stocked.Count
            && balances.Items.All(item => item.QuantityMilli == opening && stocked.Remove(item.ProductId)),
            "receipts and FIFO sales leave the expected balance for every product");

        async Task<double> PostReceiptAsync(int index, long amount, CancellationToken token)
        {
            var request = new PostReceiptRequest { DocumentId = NewId(), WarehouseId = warehouse.Id };
            request.Lines.AddRange(groups[index % groups.Length].Select(product => new ReceiptLine
            {
                ProductId = product.Id, QuantityMilli = amount, UnitCostKopecks = 15000
            }));
            var start = Stopwatch.GetTimestamp();
            var reply = await stock.PostReceiptAsync(request, deadline: Deadline(), cancellationToken: token);
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Require(!reply.Duplicate && reply.DocumentId == request.DocumentId, "receipt acknowledgement");
            return elapsed;
        }

        async Task<double> PostSaleAsync(int index, CancellationToken token)
        {
            var request = new SubmitRegisterSaleRequest { ReceiptId = NewId(), WarehouseId = warehouse.Id, RegisterId = registerId };
            request.Lines.AddRange(groups[index % groups.Length].Select(product => new SaleLine
            {
                ProductId = product.Id, QuantityMilli = quantity
            }));
            var start = Stopwatch.GetTimestamp();
            var reply = await cashier.SubmitRegisterSaleAsync(request, deadline: Deadline(), cancellationToken: token);
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Require(!reply.Duplicate && reply.DocumentId == request.ReceiptId && reply.JournalSequence > 0, "sale acknowledgement");
            return elapsed;
        }

        async Task MeasureAsync(string label, Func<int, CancellationToken, Task<double>> post)
        {
            var samples = new double[documents];
            var start = Stopwatch.GetTimestamp();
            await Parallel.ForAsync(0, documents, parallel, async (index, token) => samples[index] = await post(index, token));
            Console.WriteLine($"{label}: {documents} documents, {parallel.MaxDegreeOfParallelism} workers; "
                + $"{documents / Stopwatch.GetElapsedTime(start).TotalSeconds:F0} docs/s; {BenchmarkTimings.Percentiles(samples)}");
        }
    }

    private static async Task<SyncCatalogRequest> MeasureCatalogAsync(Stock.StockClient cashier, string label,
        SyncCatalogRequest cursor, HashSet<(CatalogChange.EntityOneofCase Entity, string Key)> expected, int workers,
        string? configuredUnit = null)
    {
        var start = Stopwatch.GetTimestamp();
        var clients = await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => ReadAllPagesAsync()));
        var elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
        Require(clients.All(client => client.Cursor.Equals(clients[0].Cursor)), "clients finish at the same cursor");
        var timings = clients.SelectMany(client => client.Timings).ToArray();
        Console.WriteLine($"{label}: {expected.Count} records and {clients[0].Timings.Count} pages per client, "
            + $"{workers} clients; {expected.Count * (long)workers / elapsed:F0} records/s total; "
            + $"page {BenchmarkTimings.Percentiles(timings)}; {elapsed:F2} s wall time");
        return clients[0].Cursor;

        async Task<(SyncCatalogRequest Cursor, List<double> Timings)> ReadAllPagesAsync()
        {
            var request = cursor.Clone();
            var seen = new HashSet<(CatalogChange.EntityOneofCase Entity, string Key)>();
            var samples = new List<double>();
            SyncCatalogReply page;
            do
            {
                var call = Stopwatch.GetTimestamp();
                page = await cashier.SyncCatalogAsync(request, deadline: Deadline());
                samples.Add(Stopwatch.GetElapsedTime(call).TotalMilliseconds);
                Require(!page.ResetRequired && page.NextRevision > request.AfterRevision && page.Changes.Count > 0
                    && (request.CacheEpoch.Length == 0 || page.CacheEpoch == request.CacheEpoch)
                    && (!page.HasMore || page.Changes.Count == request.PageSize), "page advances the expected cursor");
                foreach (var change in page.Changes)
                {
                    Require(seen.Add((change.EntityCase, CatalogKey(change))), "no duplicate catalog record");
                    if (configuredUnit is not null)
                    {
                        Require(change.Product?.Profile?.UnitId == configuredUnit, "delta contains the changed profile");
                    }
                }
                request.CacheEpoch = page.CacheEpoch;
                request.AfterRevision = page.NextRevision;
            } while (page.HasMore);
            Require(seen.SetEquals(expected), "each catalog client receives every expected record");
            return (request, samples);
        }
    }

    private static string CatalogKey(CatalogChange change) => change.EntityCase switch
    {
        CatalogChange.EntityOneofCase.Product => change.Product.Id,
        CatalogChange.EntityOneofCase.Barcode => change.Barcode.Barcode.Value,
        CatalogChange.EntityOneofCase.Unit => change.Unit.Id,
        CatalogChange.EntityOneofCase.PriceType => change.PriceType.Id,
        CatalogChange.EntityOneofCase.Price => change.Price.Id,
        CatalogChange.EntityOneofCase.VatRate => change.VatRate.Id,
        _ => throw new InvalidOperationException($"Unexpected catalog change: {change.EntityCase}.")
    };

    private static AddReferenceRequest Reference(string name, string barcode = "") =>
        new() { Id = NewId(), Name = name, SourceSystem = Source, SourceId = NewId(), Barcode = barcode };

    private static string NewId() => Guid.CreateVersion7().ToString();

    private static DateTime Deadline() => DateTime.UtcNow.AddSeconds(30);

    private static void Require(bool condition, string scenario)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Inventory load verification failed: {scenario}.");
        }
    }
}

using System.Security.Cryptography;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Inventory.V1;
using Retail.Register;

internal static class CatalogSyncScenario
{
    public static async Task RunAsync(Uri address)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var stock = new Stock.StockClient(admin);
        var commercial = new Commercial.CommercialClient(admin);
        var request = new SyncCatalogRequest { PageSize = 1 };
        SyncCatalogReply page;
        do
        {
            page = await stock.SyncCatalogAsync(request, cancellationToken: token);
            request.CacheEpoch = page.CacheEpoch;
            request.AfterRevision = page.NextRevision;
        } while (page.HasMore);
        var cursor = request.Clone();
        using var register = await RegisterSession.SignInAsync(address.AbsoluteUri,
            Environment.GetEnvironmentVariable("RetailAdmin__Login")!, Environment.GetEnvironmentVariable("RetailAdmin__Password")!,
            token);
        var directory = Directory.CreateTempSubdirectory("retail-catalog-feed-");
        try
        {
            var path = Path.Combine(directory.FullName, "stock-cache.db");
            var cache = new StockCache(path);
            await register.SyncCatalogAsync(cache, token, pageSize: 1);
            Require(cache.HasCatalog(register.Origin), "initial catalog published");

            var product = Reference("Кофе без остатков");
            product.Barcode = DemoCatalog.BarcodeFor(RandomNumberGenerator.GetInt32(1, 1_000_000_000));
            var warehouse = Reference("Склад каталога");
            var type = Reference("Розничный прайс");
            var unit = new AddMeasurementUnitRequest
            {
                Id = NewId(), Name = "Штука", Symbol = "шт.", SourceSystem = type.SourceSystem, SourceId = NewId()
            };
            await stock.AddWarehouseAsync(warehouse, cancellationToken: token);
            await stock.AddProductAsync(product, cancellationToken: token);
            await stock.AddMeasurementUnitAsync(unit, cancellationToken: token);
            await stock.ConfigureProductAsync(new ConfigureProductRequest
            {
                ProductId = product.Id,
                Profile = new ProductProfile { UnitId = unit.Id, QuantityKind = ProductQuantityKind.Piece, RequiresMarking = true }
            }, cancellationToken: token);
            await commercial.AddPriceTypeAsync(type, cancellationToken: token);
            var vat = new VatRate
            {
                Id = NewId(), Code = "feed-" + Guid.NewGuid().ToString("N"), Name = "Тестовый НДС",
                SourceSystem = type.SourceSystem, SourceId = NewId(), Treatment = VatTreatment.Rate, EffectiveFrom = "2035-01-01"
            };
            await commercial.AddVatRateAsync(vat, cancellationToken: token);
            var price = new ProductPrice
            {
                Id = NewId(), ProductId = product.Id, PriceTypeId = type.Id, SourceSystem = type.SourceSystem, SourceId = NewId(),
                VatCode = vat.Code, IncludesVat = true, AmountKopecks = 9_007_199_254_740_993L, EffectiveFrom = "2035-01-01"
            };
            await commercial.SetProductPriceAsync(price, cancellationToken: token);
            var changes = new List<CatalogChange>();
            do
            {
                page = await stock.SyncCatalogAsync(request, cancellationToken: token);
                Require(page.NextRevision > request.AfterRevision && page.Changes.Count == 1, "one changed entity per page");
                changes.Add(page.Changes[0]);
                request.AfterRevision = page.NextRevision;
            } while (page.HasMore);

            Require(changes.Count == 6 && changes.Single(item => item.Product is not null).Product.Profile.RequiresMarking
                && changes.Single(item => item.Price is not null).Price.AmountKopecks == price.AmountKopecks,
                "changes include only current entities, product details and exact 64-bit amounts");
            Require((await stock.SyncCatalogAsync(request, cancellationToken: token)).Changes.Count == 0,
                "empty page at the head");
            cursor.CacheEpoch = NewId();
            Require((await stock.SyncCatalogAsync(cursor, cancellationToken: token)).ResetRequired, "epoch change resets feed");
            Require((await stock.SyncStockAsync(new SyncStockRequest { WarehouseId = warehouse.Id }, cancellationToken: token))
                .Items.Count == 0, "catalog has no dependency on stock movements");
            await register.SyncCatalogAsync(cache, token, pageSize: 1);
            Require(cache.FindCatalogStock(register.Origin, warehouse.Id, product.Barcode).Single().QuantityMilli == 0,
                "product without a movement is searchable in SQLite");
            Require(cache.FindCatalogProduct(register.Origin, product.Barcode)!.Unit.Symbol == "шт."
                && cache.FindCatalogProduct(register.Origin, product.Barcode)!.Profile.RequiresMarking,
                "local product lookup joins its unit and profile");

            var newVat = vat.Clone();
            newVat.Id = NewId();
            newVat.SourceId = NewId();
            newVat.EffectiveFrom = "2035-02-01";
            newVat.RateBasisPoints = 1234;
            await commercial.AddVatRateAsync(newVat, cancellationToken: token);
            var first = await RevalueAsync(250);
            var second = await RevalueAsync(200);
            // Pull a second time after opening the database, as at cash register restart.
            cache = new StockCache(path);
            await register.SyncCatalogAsync(cache, token);
            var date = new DateOnly(2035, 2, 1);
            var quote = cache.FindCatalogPrice(register.Origin, product.Id, type.Id, date)!;
            Require(quote.Price.AmountKopecks == 200 && quote.VatRate.Id == newVat.Id, "local dated price and VAT");
            await stock.ReverseDocumentAsync(new ReverseDocumentRequest { DocumentId = NewId(), ReversesDocumentId = second.DocumentId },
                cancellationToken: token);
            await register.SyncCatalogAsync(cache, token);
            Require(cache.FindCatalogPrice(register.Origin, product.Id, type.Id, date)!.Price.AmountKopecks == 250,
                "tombstone restores the preceding same-day price");
            await stock.ReverseDocumentAsync(new ReverseDocumentRequest { DocumentId = NewId(), ReversesDocumentId = first.DocumentId },
                cancellationToken: token);
            await register.SyncCatalogAsync(cache, token);
            Require(cache.FindCatalogPrice(register.Origin, product.Id, type.Id, date)!.Price.AmountKopecks == price.AmountKopecks
                && cache.FindCatalogPrice(register.Origin, product.Id, type.Id, date.AddDays(-1))!.VatRate.Id == vat.Id,
                "price and VAT history remain accessible");
            var ordinary = Reference("Кофе без маркировки");
            ordinary.Barcode = DemoCatalog.BarcodeFor(RandomNumberGenerator.GetInt32(1, 1_000_000_000));
            await stock.AddProductAsync(ordinary, cancellationToken: token);
            await register.SyncCatalogAsync(cache, token);
            await stock.PostReceiptAsync(new PostReceiptRequest
            {
                DocumentId = NewId(), WarehouseId = warehouse.Id,
                Lines = { new ReceiptLine { ProductId = ordinary.Id, QuantityMilli = 2000 } }
            }, cancellationToken: token);
            await register.SyncAsync(cache, warehouse.Id, token);
            Require(cache.HasCatalogStockSnapshot(register.Origin, warehouse.Id)
                && cache.FindCatalogStock(register.Origin, warehouse.Id, ordinary.Barcode).Single().QuantityMilli == 2000,
                "catalog combines with independent stock cursor");
            Console.WriteLine("Catalog synchronization checks passed: paging, initial and incremental sync, independent stock, prices and reversals.");

            Task<DocumentReply> RevalueAsync(long amount) => commercial.PostRevaluationAsync(new PostRevaluationRequest
            {
                DocumentId = NewId(), PriceTypeId = type.Id, EffectiveFrom = "2035-02-01",
                Lines = { new RevaluationLine { ProductId = product.Id, AmountKopecks = amount } }
            }, cancellationToken: token).ResponseAsync;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static AddReferenceRequest Reference(string name) =>
        new() { Id = NewId(), Name = name, SourceSystem = "catalog_feed_test", SourceId = NewId() };

    private static string NewId() => Guid.CreateVersion7().ToString();

    private static void Require(bool condition, string description)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Catalog synchronization check failed: {description}.");
        }
    }
}

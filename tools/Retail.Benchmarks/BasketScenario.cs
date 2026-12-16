using System.Security.Cryptography;
using Grpc.Net.Client;
using Retail.Inventory.V1;
using Retail.Register;

internal static class BasketScenario
{
    public static async Task RunAsync(Uri address)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var stock = new Stock.StockClient(admin);
        var commercial = new Commercial.CommercialClient(admin);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var warehouse = Reference("Basket warehouse " + suffix);
        var piece = Reference("Basket bread " + suffix, Barcode());
        var weight = Reference("Basket cheese " + suffix, Barcode());
        var alias = Barcode();
        var retail = Reference("Basket retail " + suffix);
        var other = Reference("Basket alternate " + suffix);
        var vatCode = "VAT-" + suffix;
        var oldDate = new DateOnly(2000, 1, 1);
        var priceDate = DateOnly.FromDateTime(DateTime.Today);

        await stock.AddWarehouseAsync(warehouse, cancellationToken: token);
        await AddProductAsync(piece, "pc", 0);
        await AddProductAsync(weight, "kg", 2);
        await stock.AddProductBarcodeAsync(new AddProductBarcodeRequest
        {
            ProductId = piece.Id, Barcode = alias, SourceSystem = piece.SourceSystem, SourceId = NewId()
        }, cancellationToken: token);
        await commercial.AddPriceTypeAsync(retail, cancellationToken: token);
        await commercial.AddPriceTypeAsync(other, cancellationToken: token);
        await commercial.AddVatRateAsync(new VatRate
        {
            Id = NewId(), Code = vatCode, Name = "Basket VAT " + suffix,
            SourceSystem = retail.SourceSystem, SourceId = NewId(), Treatment = VatTreatment.Rate,
            EffectiveFrom = Date(oldDate), RateBasisPoints = 1000
        }, cancellationToken: token);
        var piecePrice = Price(piece.Id, 250, false, oldDate);
        await commercial.SetProductPriceAsync(piecePrice, cancellationToken: token);
        await commercial.SetProductPriceAsync(Price(weight.Id, 11, true, oldDate), cancellationToken: token);
        await stock.PostReceiptAsync(new PostReceiptRequest
        {
            DocumentId = NewId(), WarehouseId = warehouse.Id,
            Lines =
            {
                new ReceiptLine { ProductId = piece.Id, QuantityMilli = 5000 },
                new ReceiptLine { ProductId = weight.Id, QuantityMilli = 2000 }
            }
        }, cancellationToken: token);
        var opening = await stock.SyncStockAsync(new SyncStockRequest { WarehouseId = warehouse.Id }, cancellationToken: token);

        var path = Path.GetTempFileName();
        try
        {
            var cache = new StockCache(path);
            using var register = await RegisterSession.SignInAsync(address.AbsoluteUri,
                Environment.GetEnvironmentVariable("RetailAdmin__Login")!, Environment.GetEnvironmentVariable("RetailAdmin__Password")!,
                token);
            await register.SyncCatalogAsync(cache, token, pageSize: 2);
            var types = cache.ListCatalogPriceTypes(register.Origin);
            Require(types.Any(type => type.Id == retail.Id) && types.Any(type => type.Id == other.Id), "both price types in cache");
            var basket = new SaleBasket(cache, register.Origin, retail.Id, priceDate);
            ExpectError(() => basket.AddBarcode("0000000000000", 1000), BasketError.ProductNotFound);
            ExpectError(() => basket.AddBarcode(piece.Barcode, 500), BasketError.InvalidQuantity);
            Require(basket.Lines.Count == 0, "rejected scans leave the draft empty");
            var first = basket.AddBarcode(" " + piece.Barcode + "\r\n", 1000);
            Require(first.Price.Id == piecePrice.Id && first.TotalKopecks == 275 && first.VatKopecks == 25,
                "price exclusive of VAT");
            Require(basket.AddBarcode(alias, 1000).QuantityMilli == 2000 && basket.Lines.Count == 1,
                "both barcodes merge into the same row");
            var selected = cache.FindCatalogStock(register.Origin, warehouse.Id, weight.Name.ToUpperInvariant()).Single();
            var weighted = basket.AddProduct(selected.ProductId, 500);
            Require(weighted.Product.Unit == "kg" && weighted.TotalKopecks == 6 && weighted.VatKopecks == 1,
                "quantity by name and half-kopeck rounding of included VAT");
            ExpectError(() => basket.SetQuantity(weight.Id, 505), BasketError.InvalidQuantity);
            Require(basket.TotalKopecks == 556 && basket.VatKopecks == 51,
                "rejected quantity does not change totals");
            basket.SetQuantity(weight.Id, 750);
            Require(basket.TotalKopecks == 558 && basket.VatKopecks == 51, "valid weight edit changes the total");
            var missingPrice = new SaleBasket(cache, register.Origin, other.Id, priceDate);
            ExpectError(() => missingPrice.AddBarcode(piece.Barcode, 1000), BasketError.PriceUnavailable);
            await CheckDiscountPricesAsync(cache, register);

            cache.HoldBasket(basket, warehouse.Id, register.User);
            cache.HoldBasket(basket, warehouse.Id, register.User);
            var held = cache.ListHeldBaskets(register.Origin, register.User).Single();
            Require(held.Id == basket.ReceiptId && held.LineCount == 2 && held.TotalKopecks == 558
                && held.WarehouseId == warehouse.Id && held.PriceTypeId == retail.Id, "holding twice keeps one complete draft");

            var currentPrice = Price(piece.Id, 400, false, priceDate);
            await commercial.SetProductPriceAsync(currentPrice, cancellationToken: token);
            await register.SyncCatalogAsync(cache, token, pageSize: 2);
            var restarted = new StockCache(path);
            var restored = restarted.OpenHeldBasket(register.Origin, register.User, held.Id, held.Revision, priceDate);
            Require(restored.ReceiptId == basket.ReceiptId && restored.Lines.SequenceEqual(basket.Lines)
                && restored.AddBarcode(alias, 1000).TotalKopecks == 825, "the held draft keeps its quoted prices after a restart");
            ExpectError(() => basket.SetQuantity(piece.Id, 1000), BasketError.HeldBasketChanged);
            ExpectError(() => restarted.OpenHeldBasket(register.Origin, register.User, held.Id, held.Revision, priceDate),
                BasketError.HeldBasketChanged);
            await register.SignOutAsync(token);
            var reopened = new SaleBasket(restarted, register.Origin, retail.Id, priceDate);
            var latest = reopened.AddBarcode(piece.Barcode, 1000);
            Require(latest.Price.Id == currentPrice.Id && latest.TotalKopecks == 440, "a new draft reads the new price from SQLite");
            restored.Remove(weight.Id);
            var latestDraft = new StockCache(path).ListHeldBaskets(register.Origin, register.User).Single();
            Require(latestDraft.LineCount == 1 && latestDraft.TotalKopecks == 825, "a resumed edit survives another reopen");
            restored.Clear();
            Require(restored.Lines.Count == 0 && restored.TotalKopecks == 0
                && restarted.ListHeldBaskets(register.Origin, register.User).Count == 0, "cancellation clears a restored draft");
            ExpectError(() => restarted.OpenHeldBasket(register.Origin, register.User, held.Id, latestDraft.Revision, priceDate),
                BasketError.HeldBasketChanged);
            Require((await stock.SyncStockAsync(new SyncStockRequest { WarehouseId = warehouse.Id }, cancellationToken: token))
                .Equals(opening), "draft edits do not change balances or the server cursor");
        }
        finally
        {
            File.Delete(path);
        }

        Console.WriteLine("Basket checks passed: barcodes, quantities, dated discounts, VAT, rounding, held drafts, cancellation and stock.");
        Console.WriteLine($"Basket fixture: {warehouse.Name} | {retail.Name} | {piece.Barcode} | {alias} | {weight.Name} | {weight.Barcode}");

        async Task AddProductAsync(AddReferenceRequest product, string symbol, int decimals)
        {
            await stock.AddProductAsync(product, cancellationToken: token);
            var unit = NewId();
            await stock.AddMeasurementUnitAsync(new AddMeasurementUnitRequest
            {
                Id = unit, Name = symbol, Symbol = symbol, QuantityDecimals = decimals,
                SourceSystem = product.SourceSystem, SourceId = NewId()
            }, cancellationToken: token);
            await stock.ConfigureProductAsync(new ConfigureProductRequest
            {
                ProductId = product.Id,
                Profile = new ProductProfile
                {
                    UnitId = unit, QuantityKind = decimals == 0 ? ProductQuantityKind.Piece : ProductQuantityKind.Weighted
                }
            }, cancellationToken: token);
        }

        async Task CheckDiscountPricesAsync(StockCache cache, RegisterSession register)
        {
            var discountDate = priceDate.AddDays(-1);
            var salePrice = Price(piece.Id, 400, false, discountDate);
            salePrice.PriceTypeId = other.Id;
            salePrice.DiscountBasisPoints = 1250;
            await commercial.SetProductPriceAsync(salePrice, cancellationToken: token);
            var regular = Price(piece.Id, 400, false, priceDate);
            regular.PriceTypeId = other.Id;
            await commercial.SetProductPriceAsync(regular, cancellationToken: token);
            var free = Price(weight.Id, 11, true, discountDate);
            free.PriceTypeId = other.Id;
            free.DiscountBasisPoints = 10_000;
            await commercial.SetProductPriceAsync(free, cancellationToken: token);
            await register.SyncCatalogAsync(cache, token, pageSize: 2);

            var discounted = new SaleBasket(cache, register.Origin, other.Id, discountDate);
            var paid = discounted.AddBarcode(piece.Barcode, 1000);
            var sample = discounted.AddProduct(weight.Id, 500);
            Require(paid.TotalKopecks == 385 && paid.VatKopecks == 35 && paid.DiscountKopecks == 55
                && sample.TotalKopecks == 0 && sample.VatKopecks == 0 && sample.DiscountKopecks == 6,
                "fractional and complete discounts apply before rounding the price and VAT");
            cache.HoldBasket(discounted, warehouse.Id, register.User);
            var saved = cache.ListHeldBaskets(register.Origin, register.User).Single();
            var reopened = new StockCache(path).OpenHeldBasket(register.Origin, register.User, saved.Id, saved.Revision, priceDate);
            reopened.SetQuantity(piece.Id, 2000);
            Require(reopened.TotalKopecks == 770 && reopened.VatKopecks == 70 && reopened.DiscountKopecks == 116,
                "a suspended item keeps its discount terms after a new dated price takes effect");
            reopened.Clear();
            var nextBasket = new SaleBasket(cache, register.Origin, other.Id, priceDate);
            var undiscounted = nextBasket.AddBarcode(piece.Barcode, 1000);
            Require(undiscounted.TotalKopecks == 440 && undiscounted.DiscountKopecks == 0,
                "a new basket uses the new price without the prior discount");
        }

        ProductPrice Price(string productId, long kopecks, bool includesVat, DateOnly from) => new()
        {
            Id = NewId(), ProductId = productId, PriceTypeId = retail.Id, SourceSystem = retail.SourceSystem,
            SourceId = NewId(), EffectiveFrom = Date(from), AmountKopecks = kopecks, IncludesVat = includesVat, VatCode = vatCode
        };
    }

    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static string Barcode() => DemoCatalog.BarcodeFor(RandomNumberGenerator.GetInt32(1, 1_000_000_000));

    private static AddReferenceRequest Reference(string name, string barcode = "") =>
        new() { Id = NewId(), Name = name, Barcode = barcode, SourceSystem = "basket_fixture", SourceId = NewId() };

    private static string NewId() => Guid.CreateVersion7().ToString();

    private static void ExpectError(Action action, BasketError expected)
    {
        try
        {
            action();
        }
        catch (BasketException exception) when (exception.Error == expected)
        {
            return;
        }

        throw new InvalidOperationException($"Expected basket error {expected}.");
    }

    private static void Require(bool condition, string scenario)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Basket check failed: {scenario}.");
        }
    }
}

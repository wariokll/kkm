using System.Diagnostics;
using Retail.Register;

internal static class RegisterLoad
{
    private const int WarmCount = 100;
    private const int SampleCount = 1000;
    private const int MissingSampleCount = 150;

    public static async Task RunAsync(Uri address, string folder)
    {
        var login = Environment.GetEnvironmentVariable("RetailAdmin__Login");
        var password = Environment.GetEnvironmentVariable("RetailAdmin__Password");
        if (string.IsNullOrEmpty(login) || string.IsNullOrEmpty(password))
        {
            throw new InvalidOperationException("Set RetailAdmin__Login and RetailAdmin__Password for the benchmark.");
        }

        var data = Directory.CreateDirectory(Path.Combine(folder, $"register-load-{Guid.NewGuid():N}"));
        var cache = new StockCache(Path.Combine(data.FullName, "stock-cache.db"));
        var device = new CashFiscalEmulator(Path.Combine(data.FullName, "fiscal.db"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var token = timeout.Token;
        using var session = await RegisterSession.SignInRegisterAsync(address.AbsoluteUri, login, password, cache, token);
        var origin = session.Origin;
        var warehouse = (await session.ListWarehousesAsync(token)).Single(item => item.Name == "Benchmark warehouse");
        var sync = Stopwatch.StartNew();
        await session.SyncCatalogAsync(cache, token, pageSize: 200);
        await session.SyncAsync(cache, warehouse.Id, token);
        Console.WriteLine($"Catalog and stock sync: {sync.Elapsed.TotalSeconds:F2}s");
        var priceType = cache.ListCatalogPriceTypes(origin).Single(item => item.Name == "Benchmark retail price");
        var date = new DateOnly(2030, 1, 2);
        var actor = new FiscalOperator(Guid.Parse(session.User.Id), session.User.Login);
        await device.OpenShiftAsync(Guid.NewGuid(), actor, token);

        var barcodes = new List<double>(SampleCount);
        var names = new List<double>(SampleCount);
        var missing = new List<double>(MissingSampleCount);
        var receipts = new List<double>(SampleCount);
        for (var index = 0; index < WarmCount + SampleCount; index++)
        {
            token.ThrowIfCancellationRequested();
            var product = index * 15461 % DemoCatalog.ProductCount + 1;
            var barcode = DemoCatalog.BarcodeFor(product);
            var expected = $"Benchmark product {product}";
            var start = Stopwatch.GetTimestamp();
            var found = cache.FindCatalogStock(origin, warehouse.Id, barcode);
            Record(barcodes, index, start);
            if (found.Count != 1 || found[0].Name != expected || found[0].Barcode != barcode)
            {
                throw new InvalidOperationException($"Unexpected barcode result for {barcode}.");
            }

            start = Stopwatch.GetTimestamp();
            found = cache.FindCatalogStock(origin, warehouse.Id, expected.ToUpperInvariant());
            Record(names, index, start);
            if (!found.Any(item => item.Name == expected))
            {
                throw new InvalidOperationException($"Expected search match {expected}.");
            }

            if (index < WarmCount + MissingSampleCount)
            {
                start = Stopwatch.GetTimestamp();
                found = cache.FindCatalogStock(origin, warehouse.Id, "unknown-product-9a9s7");
                Record(missing, index, start);
                if (found.Count != 0)
                {
                    throw new InvalidOperationException("Unknown name returned results.");
                }
            }

            var saleBarcode = DemoCatalog.BarcodeFor(index * 731 % 1000 + 1);
            start = Stopwatch.GetTimestamp();
            var basket = new SaleBasket(cache, origin, priceType.Id, date, warehouse.Id);
            var line = basket.AddBarcode(saleBarcode, 1000);
            var saved = await session.SaveCashSaleAsync(cache, basket, warehouse.Id, 30_000, device, token);
            await session.FiscalizeCashSalesAsync(cache, device, token);
            Record(receipts, index, start);
            var confirmation = cache.FindFiscalConfirmation(saved.Id);
            if (line.TotalKopecks != 25_000 || saved.ChangeKopecks != 5000 || confirmation?.DocumentNumber != index + 1)
            {
                throw new InvalidOperationException($"Unexpected paid fiscal receipt {saved.Id}.");
            }
        }

        Print("Barcode", barcodes);
        Print("Name match", names);
        Print("Name miss", missing);
        Print("Barcode to receipt", receipts);
        Console.WriteLine("All catalog matches, payment totals and receipt confirmations matched.");
    }

    private static void Record(List<double> samples, int index, long start)
    {
        if (index >= WarmCount)
        {
            samples.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
    }

    private static void Print(string label, List<double> samples) =>
        Console.WriteLine($"{label}, n={samples.Count}, {BenchmarkTimings.Percentiles(samples.ToArray())}, "
            + $"above 100ms={samples.Count(value => value > 100)}");
}

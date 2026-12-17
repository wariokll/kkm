using System.Diagnostics;
using System.Globalization;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Prototype.V1;
using Retail.Register;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args is ["pilot-shift-evidence-fixture", var fixture])
{
    await PilotShiftEvidenceFixture.CreateAsync(fixture);
    return 0;
}

if (args is ["register", var folder, var scanCount] && PositiveNumber(scanCount, out var scans))
{
    RegisterDatabase.ConfigureFromEnvironment();
    await MeasureRegisterAsync(folder, scans);
    return 0;
}

if (args is ["register-load", var registerEndpoint, var registerFolder]
    && Uri.TryCreate(registerEndpoint, UriKind.Absolute, out var registerAddress))
{
    await RegisterLoad.RunAsync(registerAddress, registerFolder);
    return 0;
}

if (args is ["server", var endpoint, var writeCount, var workerCount]
    && PositiveNumber(writeCount, out var writes) && PositiveNumber(workerCount, out var workers)
    && Uri.TryCreate(endpoint, UriKind.Absolute, out var address))
{
    await MeasureServerAsync(address, writes, workers);
    return 0;
}

if (args is ["inventory", var inventoryEndpoint] && Uri.TryCreate(inventoryEndpoint, UriKind.Absolute, out var inventoryAddress))
{
    await InventoryScenario.RunAsync(inventoryAddress);
    return 0;
}

if (args is ["stock-expiry", var expiryEndpoint] && Uri.TryCreate(expiryEndpoint, UriKind.Absolute, out var expiryAddress))
{
    await StockExpiryScenario.RunAsync(expiryAddress);
    return 0;
}

if (args is ["stock-expiry-lots", var lotEndpoint] && Uri.TryCreate(lotEndpoint, UriKind.Absolute, out var lotAddress))
{
    await OrdinaryExpiryLotScenario.RunAsync(lotAddress);
    return 0;
}

if (args is ["access", var accessEndpoint] && Uri.TryCreate(accessEndpoint, UriKind.Absolute, out var accessAddress))
{
    await AccessScenario.RunAsync(accessAddress);
    return 0;
}

if (args is ["register-pin", var pinEndpoint] && Uri.TryCreate(pinEndpoint, UriKind.Absolute, out var pinAddress))
{
    await RegisterPinScenario.RunAsync(pinAddress);
    return 0;
}

if (args is ["directory", var directoryEndpoint] && Uri.TryCreate(directoryEndpoint, UriKind.Absolute, out var directoryAddress))
{
    await DirectoryScenario.RunAsync(directoryAddress);
    return 0;
}

if (args is ["catalog", var catalogEndpoint] && Uri.TryCreate(catalogEndpoint, UriKind.Absolute, out var catalogAddress))
{
    await ProductCatalogScenario.RunAsync(catalogAddress);
    return 0;
}

if (args is ["commercial", var commercialEndpoint] && Uri.TryCreate(commercialEndpoint, UriKind.Absolute, out var commercialAddress))
{
    await CommercialScenario.RunAsync(commercialAddress);
    return 0;
}

if (args is ["reception", var receptionEndpoint] && Uri.TryCreate(receptionEndpoint, UriKind.Absolute, out var receptionAddress))
{
    await ReceptionScenario.RunAsync(receptionAddress);
    return 0;
}

if (args is ["returns", var returnsEndpoint] && Uri.TryCreate(returnsEndpoint, UriKind.Absolute, out var returnsAddress))
{
    await ReturnScenario.RunAsync(returnsAddress);
    return 0;
}

if (args is ["movements", var movementEndpoint] && Uri.TryCreate(movementEndpoint, UriKind.Absolute, out var movementAddress))
{
    await StockMovementScenario.RunAsync(movementAddress);
    return 0;
}

if (args is ["counts", var countEndpoint] && Uri.TryCreate(countEndpoint, UriKind.Absolute, out var countAddress))
{
    await InventoryCountScenario.RunAsync(countAddress);
    return 0;
}

if (args is ["revaluation", var revaluationEndpoint] && Uri.TryCreate(revaluationEndpoint, UriKind.Absolute, out var revaluationAddress))
{
    await RevaluationScenario.RunAsync(revaluationAddress);
    return 0;
}

if (args is ["catalog-sync", var syncEndpoint] && Uri.TryCreate(syncEndpoint, UriKind.Absolute, out var syncAddress))
{
    await CatalogSyncScenario.RunAsync(syncAddress);
    return 0;
}

if (args is [("register-sales" or "register-sales-legacy-lab"), var saleEndpoint]
    && Uri.TryCreate(saleEndpoint, UriKind.Absolute, out var saleAddress))
{
    await RegisterSaleScenario.RunAsync(saleAddress, expectLegacyAgeAudit: args[0] == "register-sales-legacy-lab");
    return 0;
}

if (args is ["basket", var basketEndpoint] && Uri.TryCreate(basketEndpoint, UriKind.Absolute, out var basketAddress))
{
    await BasketScenario.RunAsync(basketAddress);
    return 0;
}

if (args is ["cash-sales", var cashEndpoint] && Uri.TryCreate(cashEndpoint, UriKind.Absolute, out var cashAddress))
{
    await CashSaleScenario.RunAsync(cashAddress);
    return 0;
}

if (args is ["cash-return-report", var reportEndpoint, var backOfficeDllPath]
    && Uri.TryCreate(reportEndpoint, UriKind.Absolute, out var reportAddress))
{
    if (!reportAddress.IsLoopback || Environment.GetEnvironmentVariable("RETAIL_CASH_REPORT_LAB") != "disposable-loopback")
        throw new ArgumentException("The cash report scenario uses only a disposable loopback fixture.");
    await CashSaleScenario.RunAsync(reportAddress, Path.GetFullPath(backOfficeDllPath));
    return 0;
}

if (args is ["card-crash", var crashEndpoint] && Uri.TryCreate(crashEndpoint, UriKind.Absolute, out var crashAddress))
{
    await CardCrashScenario.RunAsync(crashAddress);
    return 0;
}

if (args is ["integration-queue-lab", var queueEndpoint, var backOfficeDll]
    && Uri.TryCreate(queueEndpoint, UriKind.Absolute, out var queueAddress))
{
    await IntegrationQueueLab.RunAsync(queueAddress, Path.GetFullPath(backOfficeDll));
    return 0;
}

if (args is ["integration-exchange", var integrationEndpoint]
    && Uri.TryCreate(integrationEndpoint, UriKind.Absolute, out var integrationAddress))
{
    await IntegrationExchangeScenario.RunAsync(integrationAddress);
    return 0;
}

if (args is ["marking-check", var markingEndpoint, var piotPort]
    && PositiveNumber(piotPort, out var markingPort) && markingPort <= 65535
    && Uri.TryCreate(markingEndpoint, UriKind.Absolute, out var markingAddress))
{
    await MarkingCheckScenario.RunAsync(markingAddress, markingPort);
    return 0;
}

if (args is ["marking-age-legacy-lab", var legacyMarkingEndpoint, var legacyPiotPort]
    && PositiveNumber(legacyPiotPort, out var legacyMarkingPort) && legacyMarkingPort <= 65535
    && Uri.TryCreate(legacyMarkingEndpoint, UriKind.Absolute, out var legacyMarkingAddress))
{
    await MarkingCheckScenario.RunLegacyAgeLabAsync(legacyMarkingAddress, legacyMarkingPort);
    return 0;
}

if (args is ["marking-write-off", var writeOffEndpoint, var gisPort]
    && PositiveNumber(gisPort, out var gisMtPort) && gisMtPort <= 65535
    && Uri.TryCreate(writeOffEndpoint, UriKind.Absolute, out var writeOffAddress))
{
    await MarkingWriteOffScenario.RunAsync(writeOffAddress, gisMtPort);
    return 0;
}

if (args is ["marking-receipt", var receiptEndpoint, var receiptGis, var receiptPiot]
    && PositiveNumber(receiptGis, out var receiptGisPort) && receiptGisPort <= 65535
    && PositiveNumber(receiptPiot, out var receiptPiotPort) && receiptPiotPort <= 65535
    && Uri.TryCreate(receiptEndpoint, UriKind.Absolute, out var markingReceiptAddress))
{
    await MarkingReceiptScenario.RunAsync(markingReceiptAddress, receiptGisPort, receiptPiotPort);
    return 0;
}

if (args is ["marked-expiry", var markedExpiryEndpoint, var expiryGis, var expiryPiot]
    && PositiveNumber(expiryGis, out var expiryGisPort) && expiryGisPort <= 65535
    && PositiveNumber(expiryPiot, out var expiryPiotPort) && expiryPiotPort <= 65535
    && Uri.TryCreate(markedExpiryEndpoint, UriKind.Absolute, out var markedExpiryAddress))
{
    await MarkedExpiryScenario.RunAsync(markedExpiryAddress, expiryGisPort, expiryPiotPort);
    return 0;
}

if (args is [var egaisMode, var egaisEndpoint, var utmPort] && egaisMode is ("egais-inbox" or "egais-schedule")
    && PositiveNumber(utmPort, out var port) && port <= 65535
    && Uri.TryCreate(egaisEndpoint, UriKind.Absolute, out var egaisAddress))
{
    if (egaisMode == "egais-schedule")
    {
        await EgaisScheduleScenario.RunAsync(egaisAddress, port);
    }
    else
    {
        await EgaisInboxScenario.RunAsync(egaisAddress, port);
    }
    return 0;
}

if (args is ["card-crash-fixture", var childEndpoint, var childDirectory, var childReceipt, var childAuthor, var childBoundary]
    && Uri.TryCreate(childEndpoint, UriKind.Absolute, out var childAddress)
    && Guid.TryParseExact(childReceipt, "D", out var childReceiptId)
    && childBoundary is "before-debit" or "after-debit" or "after-fiscal")
{
    await CardCrashScenario.RunChildAsync(childAddress, childDirectory, childReceiptId, childAuthor, childBoundary);
    return 3;
}

if (args is ["fiscal-crash-fixture", var cashFile, var deviceFile, var receipt] && Guid.TryParseExact(receipt, "D", out var receiptId))
{
    await CashSaleScenario.ExitAfterFiscalCommitAsync(cashFile, deviceFile, receiptId);
    return 3;
}

if (args is ["inventory-load", var loadEndpoint, var productCount, var documentCount, var concurrency]
    && Uri.TryCreate(loadEndpoint, UriKind.Absolute, out var loadAddress)
    && PositiveNumber(productCount, out var products) && PositiveNumber(documentCount, out var documents)
    && PositiveNumber(concurrency, out var loadWorkers))
{
    await InventoryLoad.RunAsync(loadAddress, products, documents, loadWorkers);
    return 0;
}

if (args is [var auditMode, var auditEndpoint] && auditMode is "audit" or "audit-verify"
    && Uri.TryCreate(auditEndpoint, UriKind.Absolute, out var auditAddress))
{
    if (auditMode == "audit")
    {
        await AuditScenario.RunAsync(auditAddress);
        return 0;
    }

    return await AuditScenario.VerifyAsync(auditAddress) ? 0 : 1;
}

Console.Error.WriteLine("""
    Usage:
      register <data-directory> <scan-count>
      register-load <address> <data-directory>
      server <address> <write-count> <concurrency>
      inventory <address>
      stock-expiry <address>
      stock-expiry-lots <address>
      reception <address>
      access <address>
      register-pin <address>
      directory <address>
      catalog <address>
      commercial <address>
      returns <address>
      movements <address>
      counts <address>
      revaluation <address>
      catalog-sync <address>
      register-sales <address>
      register-sales-legacy-lab <loopback-address>
      basket <address>
      cash-sales <address>
      card-crash <address>
      integration-exchange <address>
      marking-check <address> <local-piot-emulator-port>
      marking-age-legacy-lab <http://127.0.0.1:port> <local-piot-emulator-port>
      marking-write-off <address> <local-gis-mt-emulator-port>
      marking-receipt <address> <local-gis-mt-emulator-port> <local-piot-emulator-port>
      marked-expiry <address> <local-gis-mt-emulator-port> <local-piot-emulator-port>
      egais-inbox <address> <local-utm-emulator-port>
      egais-schedule <address> <local-utm-emulator-port>
      inventory-load <address> <product-count> <document-count-per-type> <concurrency>
      audit <address>
      audit-verify <address>
    """);
return 2;

static bool PositiveNumber(string input, out int result) =>
    int.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out result) && result > 0;

static async Task MeasureRegisterAsync(string folder, int scans)
{
    var data = Directory.CreateDirectory(folder).FullName;
    var catalog = new DemoCatalog(Path.Combine(data, "catalog.db"));
    catalog.Initialize();
    var receipts = Path.Combine(data, $"receipts-{Guid.NewGuid():N}");
    var checkout = new Checkout(catalog, new FileReceiptPrinter(receipts));
    var random = new Random(150);
    for (var index = 0; index < 100; index++)
    {
        await ScanAsync();
    }

    var timings = new double[scans];
    for (var index = 0; index < scans; index++)
    {
        timings[index] = await ScanAsync();
    }

    Console.WriteLine($"Register: {scans} scans, {DemoCatalog.ProductCount} products; {BenchmarkTimings.Percentiles(timings)}");
    Console.WriteLine($"Receipt files (including warm-up): {receipts}");
    if (timings.Max() > 100)
    {
        Console.WriteLine("At least one scan exceeded the 100 ms target.");
    }

    async Task<double> ScanAsync()
    {
        var barcode = DemoCatalog.BarcodeFor(random.Next(1, DemoCatalog.ProductCount + 1));
        var start = Stopwatch.GetTimestamp();
        var receipt = await checkout.SellAsync(barcode);
        var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (receipt?.Product.Barcode != barcode)
        {
            throw new InvalidOperationException($"Missing or incorrect catalog entry: {barcode}.");
        }

        return elapsed;
    }
}

static async Task MeasureServerAsync(Uri address, int writes, int workers)
{
    using var channel = GrpcChannel.ForAddress(address);
    using var loginDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var client = new EventJournal.EventJournalClient(
        await BenchmarkAccess.AdminAsync(channel, address, loginDeadline.Token, required: false));
    var sample = NewEvent();
    var attempts = await Task.WhenAll(Enumerable.Range(0, 4)
        .Select(_ => client.AppendAsync(sample, deadline: DateTime.UtcNow.AddSeconds(15)).ResponseAsync));
    var original = attempts.Single(x => !x.Duplicate);
    if (original.Sequence <= 0 || attempts.Any(reply => reply.Sequence != original.Sequence))
    {
        throw new InvalidOperationException("Concurrent identical submissions produced different sequences.");
    }

    var changed = sample.Clone();
    changed.Payload = ByteString.CopyFromUtf8("changed");
    await ExpectErrorAsync(changed, StatusCode.AlreadyExists);
    await ExpectErrorAsync(new AppendEventRequest(), StatusCode.InvalidArgument);
    Console.WriteLine("Journal smoke checks passed: concurrent retries, changed payload, invalid ID.");

    for (var index = 0; index < 100; index++)
    {
        await AppendNewEventAsync(CancellationToken.None);
    }

    var timings = new double[writes];
    var start = Stopwatch.GetTimestamp();
    await Parallel.ForAsync(0, writes, new ParallelOptions { MaxDegreeOfParallelism = workers },
        async (index, cancellationToken) =>
        {
            timings[index] = await AppendNewEventAsync(cancellationToken);
        });
    var elapsed = Stopwatch.GetElapsedTime(start);
    Console.WriteLine($"Server: {writes} writes, {workers} workers; {writes / elapsed.TotalSeconds:F0} events/s; "
        + BenchmarkTimings.Percentiles(timings));

    async Task<double> AppendNewEventAsync(CancellationToken cancellationToken)
    {
        var request = NewEvent();
        var requestStart = Stopwatch.GetTimestamp();
        var reply = await client.AppendAsync(request, deadline: DateTime.UtcNow.AddSeconds(15),
            cancellationToken: cancellationToken);
        var milliseconds = Stopwatch.GetElapsedTime(requestStart).TotalMilliseconds;
        if (reply.Duplicate || reply.Sequence <= 0)
        {
            throw new InvalidOperationException("A fresh event was not appended.");
        }

        return milliseconds;
    }

    async Task ExpectErrorAsync(AppendEventRequest request, StatusCode code)
    {
        try
        {
            await client.AppendAsync(request, deadline: DateTime.UtcNow.AddSeconds(15));
        }
        catch (RpcException exception) when (exception.StatusCode == code)
        {
            return;
        }

        throw new InvalidOperationException($"Expected gRPC status {code}.");
    }
}

static AppendEventRequest NewEvent() => new()
{
    EventId = Guid.CreateVersion7().ToString(),
    EventType = "benchmark.sale",
    Payload = ByteString.CopyFrom(new byte[256])
};

internal static class BenchmarkTimings
{
    public static string Percentiles(double[] samples)
    {
        Array.Sort(samples);
        double At(double percentile) => samples[(int)Math.Ceiling(samples.Length * percentile) - 1];
        return $"p50 {At(0.50):F2} ms, p95 {At(0.95):F2} ms, p99 {At(0.99):F2} ms, max {samples[^1]:F2} ms";
    }
}

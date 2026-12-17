using Grpc.Core;
using Grpc.Net.Client;
using Retail.Audit.V1;
using Retail.Inventory.V1;

internal static class InventoryCountScenario
{
    public static async Task RunAsync(Uri address)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var stock = new Stock.StockClient(admin);
        var audit = new AuditJournal.AuditJournalClient(admin);
        var baseline = await audit.VerifyChainAsync(new VerifyChainRequest(), cancellationToken: token);
        Require(baseline.Valid, "existing audit chain");

        var warehouse = Reference("Склад инвентаризации");
        var existing = Reference("Товар в двух партиях");
        var discovered = Reference("Обнаруженный товар");
        await stock.AddWarehouseAsync(warehouse, cancellationToken: token);
        await stock.AddProductAsync(existing, cancellationToken: token);
        await stock.AddProductAsync(discovered, cancellationToken: token);
        var oldReceipt = await ReceiveAsync(3000, 100);
        var newReceipt = await ReceiveAsync(4000, 200);
        var initial = await SnapshotAsync(existing.Id);
        var unknown = await SnapshotAsync(discovered.Id);
        Require(initial.Balance.QuantityMilli == 7000 && unknown.Revision == 0 && unknown.Balance.QuantityMilli == 0,
            "snapshot covers stock and a product with no movements");

        var before = await stock.SyncStockAsync(new SyncStockRequest { WarehouseId = warehouse.Id }, cancellationToken: token);
        var count = Count(initial.CacheEpoch, Line(existing.Id, 5000, initial),
            Line(discovered.Id, 2000, unknown));
        await ExpectErrorAsync(stock.PostInventoryCountAsync(count, cancellationToken: token).ResponseAsync, StatusCode.InvalidArgument);
        Require((await SnapshotAsync(existing.Id)).Equals(initial), "missing surplus cost rolls back an earlier shortage line");
        count.Lines[1].SurplusUnitCostKopecks = 0;
        count.Lines[1].SurplusExpirationDate = "2034-01-01";
        var wrongEpoch = count.Clone();
        wrongEpoch.CacheEpoch = NewId();
        await ExpectErrorAsync(stock.PostInventoryCountAsync(wrongEpoch, cancellationToken: token).ResponseAsync, StatusCode.Aborted);
        var attempts = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => stock.PostInventoryCountAsync(count, cancellationToken: token).ResponseAsync));
        Require(attempts.Count(item => !item.Duplicate) == 1, "concurrent retry posts once");

        var shortage = await SnapshotAsync(existing.Id);
        var previousLot = shortage.Balance.Lots.Single(lot => lot.ReceiptDocumentId == oldReceipt);
        var newer = shortage.Balance.Lots.Single(lot => lot.ReceiptDocumentId == newReceipt);
        Require(previousLot.QuantityMilli == 1000 && newer.QuantityMilli == 4000, "aggregate shortage consumes FIFO");
        var surplus = (await SnapshotAsync(discovered.Id)).Balance.Lots.Single();
        Require(surplus.QuantityMilli == 2000 && surplus.UnitCostKopecks == 0 && surplus.ExpirationDate == "2034-01-01"
            && surplus.OriginDocumentId == count.DocumentId && surplus.ReceiptDocumentId.Length == 0,
            "surplus has its own cost, expiry and inventory origin");
        var movements = await stock.SyncStockAsync(new SyncStockRequest
        {
            WarehouseId = warehouse.Id, CacheEpoch = before.CacheEpoch, AfterRevision = before.NextRevision
        }, cancellationToken: token);
        Require(movements.Items.Count == 2 && movements.Items.Single(item => item.ProductId == discovered.Id).QuantityMilli == 2000,
            "published stock includes inventory differences");
        var report = await ReportAsync(count.DocumentId);
        Require(report.WarehouseId == warehouse.Id && report.Lines[0].BookQuantityMilli == 7000
            && report.Lines[0].CountedQuantityMilli == 5000 && report.Lines[1].BookQuantityMilli == 0,
            "report stores book and counted quantities");

        var stale = Count(initial.CacheEpoch, Line(existing.Id, 7000, initial));
        await ExpectErrorAsync(stock.PostInventoryCountAsync(stale, cancellationToken: token).ResponseAsync, StatusCode.Aborted);
        var sameProductTwice = Count(initial.CacheEpoch, Line(existing.Id, 5000, shortage),
            Line(existing.Id, 4000, shortage, newer.LotId));
        await ExpectErrorAsync(stock.PostInventoryCountAsync(sameProductTwice, cancellationToken: token).ResponseAsync,
            StatusCode.InvalidArgument);
        var byLot = Count(initial.CacheEpoch, Line(existing.Id, 2000, shortage, previousLot.LotId),
            Line(existing.Id, 3000, shortage, newer.LotId));
        await stock.PostInventoryCountAsync(byLot, cancellationToken: token);
        var afterLots = await SnapshotAsync(existing.Id);
        Require(afterLots.Balance.QuantityMilli == 5000 && afterLots.Balance.Lots[0].QuantityMilli == 2000
            && afterLots.Balance.Lots[1].QuantityMilli == 3000, "distinct lots can vary while aggregate stock is unchanged");
        Require(afterLots.Revision > shortage.Revision, "lot change advances snapshot revision");
        var exact = Count(initial.CacheEpoch, Line(existing.Id, 5000, afterLots));
        await stock.PostInventoryCountAsync(exact, cancellationToken: token);
        Require((await ReportAsync(exact.DocumentId)).Lines.Single().BookQuantityMilli == 5000
            && (await SnapshotAsync(existing.Id)).Revision == afterLots.Revision, "matching count is recorded without stock movement");

        var reversesLots = await ReverseAsync(byLot.DocumentId);
        Require((await ReportAsync(byLot.DocumentId)).ReversedByDocumentId == reversesLots.DocumentId,
            "reversal is visible in the report");
        var sale = new PostSaleRequest
        {
            DocumentId = NewId(), WarehouseId = warehouse.Id,
            Lines = { new SaleLine { ProductId = discovered.Id, QuantityMilli = 1000 } }
        };
        await stock.PostSaleAsync(sale, cancellationToken: token);
        var reverseCount = new ReverseDocumentRequest { DocumentId = NewId(), ReversesDocumentId = count.DocumentId };
        await ExpectErrorAsync(stock.ReverseDocumentAsync(reverseCount, cancellationToken: token).ResponseAsync,
            StatusCode.FailedPrecondition);
        await ReverseAsync(sale.DocumentId);
        await stock.ReverseDocumentAsync(reverseCount, cancellationToken: token);
        Require((await SnapshotAsync(discovered.Id)).Balance.QuantityMilli == 0
            && (await SnapshotAsync(existing.Id)).Balance.Equals(initial.Balance), "reversal restores both initial balances");
        var records = await audit.ListEntriesAsync(new ListEntriesRequest { AfterPosition = baseline.CheckedEntries },
            cancellationToken: token);
        Require(records.Entries.Count(item => item.Action == "inventory.inventory_count_posted"
            && item.SubjectId == count.DocumentId) == 1, "audit records the count once");
        // A mixed document cannot silently add stock on the ordinary line either.
        var unit = await stock.AddMeasurementUnitAsync(new()
        {
            Id = NewId(), Name = "Fixture piece", Symbol = "шт", SourceSystem = "stock_boundary", SourceId = NewId()
        }, cancellationToken: token);
        foreach (var category in new[] { "catalog-flag", "marking-group", "alcohol-profile" })
        {
            var regulated = Reference(category);
            await stock.AddProductAsync(regulated, cancellationToken: token);
            var profile = new ProductProfile { UnitId = unit.Id, QuantityKind = ProductQuantityKind.Piece,
                RequiresMarking = category == "catalog-flag" };
            if (category == "alcohol-profile")
                profile.Alcohol = new() { Kind = "fixture", VolumeMilliliters = 500, ProductKindCode = "000" };
            await stock.ConfigureProductAsync(new() { ProductId = regulated.Id, Profile = profile,
                MarkingGroupId = category == "marking-group" ? 13 : 0 }, cancellationToken: token);
            var beforeOrdinary = await SnapshotAsync(existing.Id);
            var beforeRegulated = await SnapshotAsync(regulated.Id);
            var intake = new PostReceiptRequest
            {
                DocumentId = NewId(), WarehouseId = warehouse.Id,
                Lines = { new ReceiptLine { ProductId = existing.Id, QuantityMilli = 1000 },
                    new ReceiptLine { ProductId = regulated.Id, QuantityMilli = 1000 } }
            };
            await ExpectErrorAsync(stock.PostReceiptAsync(intake, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
            var regulatedSurplus = Line(regulated.Id, 1000, beforeRegulated);
            regulatedSurplus.SurplusUnitCostKopecks = 100;
            var mixed = Count(beforeOrdinary.CacheEpoch,
                Line(existing.Id, beforeOrdinary.Balance.QuantityMilli - 1000, beforeOrdinary), regulatedSurplus);
            await ExpectErrorAsync(stock.PostInventoryCountAsync(mixed, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
            await ExpectErrorAsync(stock.GetDocumentAsync(new() { DocumentId = intake.DocumentId }, cancellationToken: token).ResponseAsync,
                StatusCode.NotFound);
            await ExpectErrorAsync(ReportAsync(mixed.DocumentId), StatusCode.NotFound);
            Require((await SnapshotAsync(existing.Id)).Equals(beforeOrdinary) && (await SnapshotAsync(regulated.Id)).Equals(beforeRegulated),
                "ordinary receipt and count refuse " + category + " without changing either product");
        }
        Console.WriteLine("Inventory count checks passed: snapshots, shortages, surpluses, lots, rollback, sync and reversal.");

        async Task<string> ReceiveAsync(long quantity, long cost)
        {
            var receipt = await stock.PostReceiptAsync(new PostReceiptRequest
            {
                DocumentId = NewId(), WarehouseId = warehouse.Id,
                Lines = { new ReceiptLine { ProductId = existing.Id, QuantityMilli = quantity, UnitCostKopecks = cost } }
            }, cancellationToken: token);
            return receipt.DocumentId;
        }

        Task<InventorySnapshot> SnapshotAsync(string product) => stock.GetInventorySnapshotAsync(new GetBalanceRequest
        {
            WarehouseId = warehouse.Id, ProductId = product
        }, cancellationToken: token).ResponseAsync;

        PostInventoryCountRequest Count(string epoch, params InventoryCountLine[] lines)
        {
            var result = new PostInventoryCountRequest { DocumentId = NewId(), WarehouseId = warehouse.Id, CacheEpoch = epoch };
            result.Lines.AddRange(lines);
            return result;
        }

        Task<InventoryCount> ReportAsync(string document) =>
            stock.GetInventoryCountAsync(new GetInventoryCountRequest { DocumentId = document }, cancellationToken: token).ResponseAsync;

        Task<DocumentReply> ReverseAsync(string document) => stock.ReverseDocumentAsync(new ReverseDocumentRequest
        {
            DocumentId = NewId(), ReversesDocumentId = document
        }, cancellationToken: token).ResponseAsync;
    }

    private static InventoryCountLine Line(string product, long quantity, InventorySnapshot snapshot, long lot = 0) =>
        new() { ProductId = product, CountedQuantityMilli = quantity, ExpectedRevision = snapshot.Revision, LotId = lot };

    private static AddReferenceRequest Reference(string name) =>
        new() { Id = NewId(), Name = name, SourceSystem = "inventory_count_test", SourceId = NewId() };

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
            throw new InvalidOperationException($"Inventory count check failed: {description}.");
        }
    }
}

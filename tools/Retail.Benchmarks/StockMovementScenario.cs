using Grpc.Core;
using Grpc.Net.Client;
using Retail.Audit.V1;
using Retail.Inventory.V1;

internal static class StockMovementScenario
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

        var source = Reference("Склад-отправитель");
        var destination = Reference("Склад-получатель");
        var third = Reference("Третий склад");
        var product = Reference("Товар для перемещения");
        var empty = Reference("Товар без остатка");
        await stock.AddWarehouseAsync(source, cancellationToken: token);
        await stock.AddWarehouseAsync(destination, cancellationToken: token);
        await stock.AddWarehouseAsync(third, cancellationToken: token);
        await stock.AddProductAsync(product, cancellationToken: token);
        await stock.AddProductAsync(empty, cancellationToken: token);
        var older = Receipt(source.Id, 4000, 100, "2033-01-01");
        var newer = Receipt(source.Id, 6000, 200, "2033-02-01");
        var existing = Receipt(destination.Id, 2000, 50, "2033-03-01");
        await stock.PostReceiptAsync(older, cancellationToken: token);
        await stock.PostReceiptAsync(newer, cancellationToken: token);
        await stock.PostReceiptAsync(existing, cancellationToken: token);
        var initial = await BalanceAsync(source.Id);
        var olderLot = Lot(initial, older.DocumentId);
        var newerLot = Lot(initial, newer.DocumentId);
        var destinationLot = Lot(await BalanceAsync(destination.Id), existing.DocumentId);
        await ExpectErrorAsync(stock.PostWriteOffAsync(WriteOff(Line(1000, destinationLot.LotId)),
            cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
        var failed = WriteOff(Line(1000), new StockMovementLine { ProductId = empty.Id, QuantityMilli = 1000 });
        await ExpectErrorAsync(stock.PostWriteOffAsync(failed, cancellationToken: token).ResponseAsync,
            StatusCode.FailedPrecondition);
        Require((await BalanceAsync(source.Id)).Equals(initial), "failed write-offs leave both lots intact");

        var writeOff = WriteOff(Line(1500), Line(1000, newerLot.LotId), Line(500, newerLot.LotId));
        await stock.PostWriteOffAsync(writeOff, cancellationToken: token);
        Require((await stock.PostWriteOffAsync(writeOff, cancellationToken: token)).Duplicate, "write-off replay");
        var afterWriteOff = await BalanceAsync(source.Id);
        Require(afterWriteOff.QuantityMilli == 7000 && Lot(afterWriteOff, older.DocumentId).QuantityMilli == 2500
            && Lot(afterWriteOff, newer.DocumentId).QuantityMilli == 4500, "selected and FIFO write-off lines use the correct lots");

        var sourceCursor = await SyncAsync(source.Id);
        var destinationCursor = await SyncAsync(destination.Id);
        var transfer = Transfer(source.Id, destination.Id, Line(4000));
        var attempts = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => stock.PostTransferAsync(transfer, cancellationToken: token).ResponseAsync));
        Require(attempts.Count(item => !item.Duplicate) == 1, "concurrent transfer replay");
        var transferred = await BalanceAsync(destination.Id);
        var derivedOldest = Lot(transferred, older.DocumentId);
        var derivedNewest = Lot(transferred, newer.DocumentId);
        Require(transferred.QuantityMilli == 6000 && derivedOldest.QuantityMilli == 2500 && derivedNewest.QuantityMilli == 1500
            && derivedOldest.LotId != olderLot.LotId && derivedOldest.TransferredFromLotId == olderLot.LotId
            && derivedNewest.TransferredFromLotId == newerLot.LotId && derivedOldest.UnitCostKopecks == olderLot.UnitCostKopecks
            && derivedNewest.UnitCostKopecks == newerLot.UnitCostKopecks && derivedOldest.ExpirationDate == olderLot.ExpirationDate
            && derivedNewest.ExpirationDate == newerLot.ExpirationDate, "destination lots retain original metadata and provenance");
        Require((await SyncAsync(source.Id, sourceCursor)).Items.Single().QuantityMilli == 3000
            && (await SyncAsync(destination.Id, destinationCursor)).Items.Single().QuantityMilli == 6000,
            "transfer updates the synchronization cursor on both warehouses");

        var onward = Transfer(destination.Id, third.Id, Line(500, derivedOldest.LotId));
        await stock.PostTransferAsync(onward, cancellationToken: token);
        var chained = Lot(await BalanceAsync(third.Id), older.DocumentId);
        Require(chained.QuantityMilli == 500 && chained.TransferredFromLotId == derivedOldest.LotId,
            "a selected derived lot keeps its history across two transfers");
        var reverseTransfer = Reverse(transfer.DocumentId);
        await ExpectErrorAsync(stock.ReverseDocumentAsync(reverseTransfer, cancellationToken: token).ResponseAsync,
            StatusCode.FailedPrecondition);
        Require((await BalanceAsync(source.Id)).QuantityMilli == 3000
            && (await BalanceAsync(destination.Id)).QuantityMilli == 5500, "failed reversal does not change either warehouse");
        await stock.ReverseDocumentAsync(Reverse(onward.DocumentId), cancellationToken: token);
        await stock.ReverseDocumentAsync(reverseTransfer, cancellationToken: token);
        Require((await BalanceAsync(source.Id)).Equals(afterWriteOff) && (await BalanceAsync(destination.Id)).QuantityMilli == 2000
            && (await SyncAsync(third.Id)).Items.Single().QuantityMilli == 0, "reversals restore source and destination balances");
        await stock.ReverseDocumentAsync(Reverse(writeOff.DocumentId), cancellationToken: token);
        Require((await BalanceAsync(source.Id)).Equals(initial), "write-off reversal restores its original lots");

        var priority = WriteOff(Line(3500), Line(1500, olderLot.LotId));
        await stock.PostWriteOffAsync(priority, cancellationToken: token);
        Require((await BalanceAsync(source.Id)).Lots.Single().QuantityMilli == 5000,
            "explicit reservations take precedence over FIFO");
        await stock.ReverseDocumentAsync(Reverse(priority.DocumentId), cancellationToken: token);

        await ExpectErrorAsync(stock.PostTransferAsync(Transfer(source.Id, source.Id, Line(1000)), cancellationToken: token)
            .ResponseAsync, StatusCode.InvalidArgument);
        await ExpectErrorAsync(stock.PostTransferAsync(Transfer(source.Id, NewId(), Line(1000)), cancellationToken: token)
            .ResponseAsync, StatusCode.NotFound);
        var competing = await Task.WhenAll(
            TryTransferAsync(Transfer(source.Id, destination.Id, Line(6000))),
            TryTransferAsync(Transfer(source.Id, third.Id, Line(6000))));
        Require(competing.Count(success => success) == 1
            && (await BalanceAsync(source.Id)).QuantityMilli == 4000, "competing transfers cannot oversell stock");
        Require((await BalanceAsync(destination.Id)).QuantityMilli + (await BalanceAsync(third.Id)).QuantityMilli == 8000,
            "only one competing transfer reached its destination");

        var otherReceipt = Receipt(source.Id, 2000, 50, "2033-04-01", empty.Id);
        await stock.PostReceiptAsync(otherReceipt, cancellationToken: token);
        var otherBalance = await BalanceAsync(source.Id, empty.Id);
        var otherLine = new StockMovementLine
        {
            ProductId = empty.Id, QuantityMilli = 1000, LotId = newerLot.LotId
        };
        var mixed = WriteOff(Line(1000), otherLine);
        await ExpectErrorAsync(stock.PostWriteOffAsync(mixed, cancellationToken: token).ResponseAsync,
            StatusCode.FailedPrecondition);
        Require((await BalanceAsync(source.Id)).QuantityMilli == 4000
            && (await BalanceAsync(source.Id, empty.Id)).Equals(otherBalance),
            "a reserved lot from a different product rolls back the whole document");
        mixed.Lines[1].LotId = otherBalance.Lots.Single().LotId;
        await stock.PostWriteOffAsync(mixed, cancellationToken: token);
        Require((await BalanceAsync(source.Id)).QuantityMilli == 3000
            && (await BalanceAsync(source.Id, empty.Id)).QuantityMilli == 1000,
            "FIFO and explicit reservations stay independent across products");
        await stock.ReverseDocumentAsync(Reverse(mixed.DocumentId), cancellationToken: token);

        var records = await audit.ListEntriesAsync(new ListEntriesRequest { AfterPosition = baseline.CheckedEntries },
            cancellationToken: token);
        Require(records.Entries.Count(item => item.Action == "inventory.transfer_posted" && item.SubjectId == transfer.DocumentId) == 1
            && records.Entries.Count(item => item.Action == "inventory.write_off_posted" && item.SubjectId == writeOff.DocumentId) == 1,
            "audit records each operation once");
        Console.WriteLine("Stock movement checks passed: selected lots, FIFO, transfers, provenance, reversals, concurrency and sync.");

        PostReceiptRequest Receipt(string warehouse, long quantity, long cost, string expires, string? productId = null) => new()
        {
            DocumentId = NewId(), WarehouseId = warehouse,
            Lines = { new ReceiptLine { ProductId = productId ?? product.Id, QuantityMilli = quantity, UnitCostKopecks = cost, ExpirationDate = expires } }
        };

        StockMovementLine Line(long quantity, long lot = 0) =>
            new() { ProductId = product.Id, QuantityMilli = quantity, LotId = lot };

        PostWriteOffRequest WriteOff(params StockMovementLine[] lines)
        {
            var request = new PostWriteOffRequest { DocumentId = NewId(), WarehouseId = source.Id, Reason = "Порча" };
            request.Lines.AddRange(lines);
            return request;
        }

        Task<GetBalanceReply> BalanceAsync(string warehouse, string? productId = null) => stock.GetBalanceAsync(new GetBalanceRequest
        {
            WarehouseId = warehouse, ProductId = productId ?? product.Id
        }, cancellationToken: token).ResponseAsync;

        Task<SyncStockReply> SyncAsync(string warehouse, SyncStockReply? cursor = null) =>
            stock.SyncStockAsync(new SyncStockRequest
            {
                WarehouseId = warehouse, CacheEpoch = cursor?.CacheEpoch ?? "", AfterRevision = cursor?.NextRevision ?? 0
            }, cancellationToken: token).ResponseAsync;

        async Task<bool> TryTransferAsync(PostTransferRequest request)
        {
            try
            {
                await stock.PostTransferAsync(request, cancellationToken: token);
                return true;
            }
            catch (RpcException exception) when (exception.StatusCode == StatusCode.FailedPrecondition)
            {
                return false;
            }
        }
    }

    private static PostTransferRequest Transfer(string source, string destination, StockMovementLine line) =>
        new() { DocumentId = NewId(), FromWarehouseId = source, ToWarehouseId = destination, Lines = { line } };

    private static StockLot Lot(GetBalanceReply reply, string receipt) =>
        reply.Lots.Single(lot => lot.ReceiptDocumentId == receipt);

    private static AddReferenceRequest Reference(string name) =>
        new() { Id = NewId(), Name = name, SourceSystem = "stock_movements_test", SourceId = NewId() };

    private static ReverseDocumentRequest Reverse(string id) => new() { DocumentId = NewId(), ReversesDocumentId = id };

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
            throw new InvalidOperationException($"Stock movement check failed: {description}.");
        }
    }
}

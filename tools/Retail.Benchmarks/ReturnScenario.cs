using Grpc.Core;
using Grpc.Net.Client;
using Retail.Audit.V1;
using Retail.Inventory.V1;

internal static class ReturnScenario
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
        var baseline = await audit.VerifyChainAsync(new VerifyChainRequest(), cancellationToken: token);
        Require(baseline.Valid, "existing audit chain");
        var supplier = Party(supplier: true);
        var customer = Party(supplier: false);
        await commercial.AddCounterpartyAsync(supplier, cancellationToken: token);
        await commercial.AddCounterpartyAsync(customer, cancellationToken: token);

        var warehouse = Reference("Склад возвратов");
        var product = Reference("Товар для возврата");
        var unrelated = Reference("Другой товар");
        await stock.AddWarehouseAsync(warehouse, cancellationToken: token);
        await stock.AddProductAsync(product, cancellationToken: token);
        await stock.AddProductAsync(unrelated, cancellationToken: token);
        var older = Receipt(5000, 100, "2034-01-01");
        var newer = Receipt(7000, 200, "2034-02-01");
        var spare = Receipt(3000, 300, "2034-03-01");
        await stock.PostReceiptAsync(older, cancellationToken: token);
        await stock.PostReceiptAsync(newer, cancellationToken: token);
        await stock.PostReceiptAsync(spare, cancellationToken: token);

        var sale = Sale(6000);
        await stock.PostSaleAsync(sale, cancellationToken: token);
        var beforeReturns = await stock.SyncStockAsync(new SyncStockRequest { WarehouseId = warehouse.Id },
            cancellationToken: token);
        var beforeBalance = await BalanceAsync();
        Require(beforeBalance.QuantityMilli == 9000, "sale consumes the first lot and part of the second");
        await ExpectErrorAsync(stock.PostSupplierReturnAsync(Return(newer.DocumentId, 7000), cancellationToken: token)
            .ResponseAsync, StatusCode.FailedPrecondition);
        await ExpectErrorAsync(stock.PostCustomerReturnAsync(Return(older.DocumentId, 1000), cancellationToken: token)
            .ResponseAsync, StatusCode.FailedPrecondition);
        await ExpectErrorAsync(stock.PostCustomerReturnAsync(Return(NewId(), 1000), cancellationToken: token)
            .ResponseAsync, StatusCode.NotFound);

        var partial = Return(sale.DocumentId, 5500);
        partial.Lines.Add(new SaleLine { ProductId = unrelated.Id, QuantityMilli = 1000 });
        await ExpectErrorAsync(stock.PostCustomerReturnAsync(partial, cancellationToken: token).ResponseAsync,
            StatusCode.FailedPrecondition);
        Require((await BalanceAsync()).Equals(beforeBalance), "failed multiline return does not restore stock");
        partial.Lines.RemoveAt(1);
        await stock.PostCustomerReturnAsync(partial, cancellationToken: token);
        Require((await stock.PostCustomerReturnAsync(partial, cancellationToken: token)).Duplicate, "customer return replay");
        var restored = await BalanceAsync();
        Require(restored.QuantityMilli == 14500 && Lot(restored, older.DocumentId).QuantityMilli == 5000
            && Lot(restored, older.DocumentId).UnitCostKopecks == 100
            && Lot(restored, older.DocumentId).ExpirationDate == "2034-01-01"
            && Lot(restored, newer.DocumentId).QuantityMilli == 6500, "returns use the original sale lots in order");
        Require((await PartyAsync(partial.DocumentId)).Counterparty.Id == customer.Id, "customer inherited from original sale");
        await ExpectErrorAsync(stock.ReverseDocumentAsync(Reverse(sale.DocumentId), cancellationToken: token).ResponseAsync,
            StatusCode.FailedPrecondition);

        var competing = new[] { Return(sale.DocumentId, 500), Return(sale.DocumentId, 500) };
        var results = await Task.WhenAll(competing.Select(TryCustomerReturnAsync));
        Require(results.Count(result => result) == 1, "concurrent returns cannot exceed original sale");
        var finalCustomerReturn = competing[results[0] ? 0 : 1];
        Require((await BalanceAsync()).QuantityMilli == 15000, "only one competing return affected stock");
        var delta = await stock.SyncStockAsync(new SyncStockRequest
        {
            WarehouseId = warehouse.Id, CacheEpoch = beforeReturns.CacheEpoch, AfterRevision = beforeReturns.NextRevision
        }, cancellationToken: token);
        Require(delta.Items.Single().QuantityMilli == 15000, "restored stock reaches synchronization");

        var resale = Sale(1000);
        await stock.PostSaleAsync(resale, cancellationToken: token);
        var reversePartial = Reverse(partial.DocumentId);
        await ExpectErrorAsync(stock.ReverseDocumentAsync(reversePartial, cancellationToken: token).ResponseAsync,
            StatusCode.FailedPrecondition);
        await stock.ReverseDocumentAsync(Reverse(resale.DocumentId), cancellationToken: token);
        await stock.ReverseDocumentAsync(reversePartial, cancellationToken: token);
        await stock.ReverseDocumentAsync(Reverse(finalCustomerReturn.DocumentId), cancellationToken: token);
        await stock.ReverseDocumentAsync(Reverse(sale.DocumentId), cancellationToken: token);
        Require((await BalanceAsync()).QuantityMilli == 15000, "original sale is reversible after reversing its returns");
        await ExpectErrorAsync(stock.PostCustomerReturnAsync(Return(sale.DocumentId, 1000), cancellationToken: token)
            .ResponseAsync, StatusCode.FailedPrecondition);

        var outbound = Return(newer.DocumentId, 1000);
        await stock.PostSupplierReturnAsync(outbound, cancellationToken: token);
        Require((await stock.PostSupplierReturnAsync(outbound, cancellationToken: token)).Duplicate, "supplier return replay");
        var shipped = await BalanceAsync();
        Require(Lot(shipped, older.DocumentId).QuantityMilli == 5000 && Lot(shipped, newer.DocumentId).QuantityMilli == 6000
            && Lot(shipped, spare.DocumentId).QuantityMilli == 3000, "supplier return deducts from its receipt, not other lots");
        Require((await PartyAsync(outbound.DocumentId)).Counterparty.Id == supplier.Id, "supplier inherited from original receipt");
        await ExpectErrorAsync(stock.ReverseDocumentAsync(Reverse(newer.DocumentId), cancellationToken: token).ResponseAsync,
            StatusCode.FailedPrecondition);
        await stock.ReverseDocumentAsync(Reverse(outbound.DocumentId), cancellationToken: token);
        Require((await BalanceAsync()).QuantityMilli == 15000, "supplier return reversal restores its lot");

        var entries = await audit.ListEntriesAsync(new ListEntriesRequest { AfterPosition = baseline.CheckedEntries },
            cancellationToken: token);
        Require(entries.Entries.Count(item => item.Action == "inventory.customer_return_posted"
            && item.SubjectId == partial.DocumentId) == 1 && entries.Entries.Count(item =>
            item.Action == "inventory.supplier_return_posted" && item.SubjectId == outbound.DocumentId) == 1,
            "returns recorded once in audit");
        Console.WriteLine("Return checks passed: original lots, partial returns, competing requests, reversals, counterparties and sync.");

        PostReceiptRequest Receipt(long quantity, long cost, string expires) => new()
        {
            DocumentId = NewId(), WarehouseId = warehouse.Id, SupplierId = supplier.Id,
            Lines = { new ReceiptLine { ProductId = product.Id, QuantityMilli = quantity, UnitCostKopecks = cost, ExpirationDate = expires } }
        };

        PostSaleRequest Sale(long quantity) => new()
        {
            DocumentId = NewId(), WarehouseId = warehouse.Id, CustomerId = customer.Id,
            Lines = { new SaleLine { ProductId = product.Id, QuantityMilli = quantity } }
        };

        PostStockReturnRequest Return(string original, long quantity) => new()
        {
            DocumentId = NewId(), OriginalDocumentId = original,
            Lines = { new SaleLine { ProductId = product.Id, QuantityMilli = quantity } }
        };

        Task<GetBalanceReply> BalanceAsync() => stock.GetBalanceAsync(new GetBalanceRequest
        {
            WarehouseId = warehouse.Id, ProductId = product.Id
        }, cancellationToken: token).ResponseAsync;

        Task<GetDocumentCounterpartyReply> PartyAsync(string id) =>
            stock.GetDocumentCounterpartyAsync(new GetDocumentCounterpartyRequest { DocumentId = id },
                cancellationToken: token).ResponseAsync;

        async Task<bool> TryCustomerReturnAsync(PostStockReturnRequest request)
        {
            try
            {
                await stock.PostCustomerReturnAsync(request, cancellationToken: token);
                return true;
            }
            catch (RpcException exception) when (exception.StatusCode == StatusCode.FailedPrecondition)
            {
                return false;
            }
        }
    }

    private static StockLot Lot(GetBalanceReply balance, string receipt) =>
        balance.Lots.Single(lot => lot.ReceiptDocumentId == receipt);

    private static AddReferenceRequest Reference(string name) =>
        new() { Id = NewId(), Name = name, SourceSystem = "return_test", SourceId = NewId() };

    private static AddCounterpartyRequest Party(bool supplier) =>
        new() { Id = NewId(), Name = supplier ? "Поставщик возврата" : "Покупатель возврата", SourceSystem = "return_test",
            SourceId = NewId(), Supplier = supplier, Customer = !supplier };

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
            throw new InvalidOperationException($"Return check failed: {description}.");
        }
    }
}

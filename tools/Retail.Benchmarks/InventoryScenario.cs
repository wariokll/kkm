using Grpc.Core;
using Grpc.Net.Client;
using Retail.Inventory.V1;

internal static class InventoryScenario
{
    public static async Task RunAsync(Uri address)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var client = new Stock.StockClient(await BenchmarkAccess.AdminAsync(channel, address, token));
        var warehouse = Reference("Warehouse");
        var product = Reference("Product");
        var other = Reference("Other product");
        Require(!(await client.AddWarehouseAsync(warehouse, cancellationToken: token)).Duplicate, "new warehouse");
        Require((await client.AddWarehouseAsync(warehouse, cancellationToken: token)).Duplicate, "warehouse replay");
        await client.AddProductAsync(product, cancellationToken: token);
        await client.AddProductAsync(other, cancellationToken: token);
        var conflict = product.Clone();
        conflict.Id = NewId();
        await ExpectErrorAsync(client.AddProductAsync(conflict, cancellationToken: token).ResponseAsync,
            StatusCode.AlreadyExists);

        var first = Receipt(product.Id, 5000, 200, "2028-07-01");
        var second = Receipt(product.Id, 7000, 250);
        await client.PostReceiptAsync(first, cancellationToken: token);
        Require((await client.PostReceiptAsync(first, cancellationToken: token)).Duplicate, "receipt replay");
        await client.PostReceiptAsync(second, cancellationToken: token);
        var opening = await BalanceAsync(product.Id);
        Require(opening.QuantityMilli == 12000 && opening.Lots.Count == 2, "opening balance");
        Require(opening.Lots[0].ReceiptDocumentId == first.DocumentId && opening.Lots[0].ExpirationDate == "2028-07-01",
            "receipt lot and expiration date");
        Require(opening.Lots[1].ExpirationDate == "", "optional expiration date");

        var sale = Sale(product.Id, 6000);
        var attempts = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => client.PostSaleAsync(sale, cancellationToken: token).ResponseAsync));
        Require(attempts.Count(reply => !reply.Duplicate) == 1, "concurrent document replay");
        var afterSale = await BalanceAsync(product.Id);
        Require(afterSale.QuantityMilli == 6000 && afterSale.Lots.Count == 1, "balance after sale");
        Require(afterSale.Lots[0].ReceiptDocumentId == second.DocumentId && afterSale.Lots[0].UnitCostKopecks == 250,
            "FIFO allocation and remaining lot cost");
        var changed = sale.Clone();
        changed.Lines[0].QuantityMilli++;
        await ExpectErrorAsync(client.PostSaleAsync(changed, cancellationToken: token).ResponseAsync, StatusCode.AlreadyExists);

        var reverseReceipt = Reverse(first.DocumentId);
        await ExpectErrorAsync(client.ReverseDocumentAsync(reverseReceipt, cancellationToken: token).ResponseAsync,
            StatusCode.FailedPrecondition);
        var reverseSale = Reverse(sale.DocumentId);
        await client.ReverseDocumentAsync(reverseSale, cancellationToken: token);
        Require((await client.ReverseDocumentAsync(reverseSale, cancellationToken: token)).Duplicate, "reversal replay");
        Require((await BalanceAsync(product.Id)).Equals(opening), "sale reversal restores original lots");
        await ExpectErrorAsync(client.ReverseDocumentAsync(Reverse(sale.DocumentId), cancellationToken: token).ResponseAsync,
            StatusCode.FailedPrecondition);
        await client.ReverseDocumentAsync(reverseReceipt, cancellationToken: token);
        Require((await BalanceAsync(product.Id)).QuantityMilli == 7000, "receipt reversal after restored stock");

        var combined = Sale(product.Id, 1000);
        combined.Lines.Add(new SaleLine { ProductId = other.Id, QuantityMilli = 1000 });
        await ExpectErrorAsync(client.PostSaleAsync(combined, cancellationToken: token).ResponseAsync,
            StatusCode.FailedPrecondition);
        Require((await BalanceAsync(product.Id)).QuantityMilli == 7000, "failed multi-line sale rolls back");

        await client.PostReceiptAsync(Receipt(other.Id, 1000, 100), cancellationToken: token);
        Require(!(await client.PostSaleAsync(combined, cancellationToken: token)).Duplicate, "retry after rollback");
        Require((await BalanceAsync(other.Id)).QuantityMilli == 0, "second item from the retried sale");
        Require((await BalanceAsync(product.Id)).QuantityMilli == 6000, "first item from the retried sale");

        var competing = await Task.WhenAll(TrySaleAsync(Sale(product.Id, 5000)), TrySaleAsync(Sale(product.Id, 5000)));
        Require(competing.Count(success => success) == 1, "competing sales cannot oversell");
        Require((await BalanceAsync(product.Id)).QuantityMilli == 1000, "balance after competing sales");
        Console.WriteLine("Inventory checks passed: references, FIFO, expiration, reversals, retries, rollback, concurrent sales.");

        PostReceiptRequest Receipt(string productId, long quantity, long cost, string expiration = "") => new()
        {
            DocumentId = NewId(),
            WarehouseId = warehouse.Id,
            Lines = { new ReceiptLine { ProductId = productId, QuantityMilli = quantity, UnitCostKopecks = cost, ExpirationDate = expiration } }
        };

        PostSaleRequest Sale(string productId, long quantity) => new()
        {
            DocumentId = NewId(),
            WarehouseId = warehouse.Id,
            Lines = { new SaleLine { ProductId = productId, QuantityMilli = quantity } }
        };

        async Task<GetBalanceReply> BalanceAsync(string productId) =>
            await client.GetBalanceAsync(new GetBalanceRequest { WarehouseId = warehouse.Id, ProductId = productId },
                cancellationToken: token);

        async Task<bool> TrySaleAsync(PostSaleRequest request)
        {
            try
            {
                await client.PostSaleAsync(request, cancellationToken: token);
                return true;
            }
            catch (RpcException exception) when (exception.StatusCode == StatusCode.FailedPrecondition)
            {
                return false;
            }
        }
    }

    private static AddReferenceRequest Reference(string name) =>
        new() { Id = NewId(), Name = name, SourceSystem = "acceptance", SourceId = NewId() };

    private static ReverseDocumentRequest Reverse(string original) =>
        new() { DocumentId = NewId(), ReversesDocumentId = original };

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

    private static void Require(bool condition, string scenario)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Inventory check failed: {scenario}.");
        }
    }
}

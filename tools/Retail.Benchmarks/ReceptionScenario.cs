using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Inventory.V1;
using Retail.Reception.V1;

internal static class ReceptionScenario
{
    internal static async Task RunAsync(Uri address)
    {
        if (!address.IsLoopback)
        {
            throw new InvalidOperationException("Run the reception acceptance test only against a local test server.");
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = limit.Token;
        using var channel = GrpcChannel.ForAddress(address);
        var invoker = await BenchmarkAccess.AdminAsync(channel, address, token);
        var desk = await Employee("stock_clerk");
        var accountant = await Employee("accountant");
        var cashier = await Employee("cashier");
        var stock = new Stock.StockClient(invoker);
        var commercial = new Commercial.CommercialClient(invoker);
        var unauthenticated = new ReceptionDesk.ReceptionDeskClient(channel);
        await ExpectAsync(unauthenticated.ListReceiptsAsync(new(), cancellationToken: token).ResponseAsync, StatusCode.Unauthenticated);
        await ExpectAsync(cashier.ListReceiptsAsync(new(), cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);

        string supplier = Id(), warehouse = Id(), product = Id();
        await commercial.AddCounterpartyAsync(new AddCounterpartyRequest
        {
            Id = supplier, Name = "Тестовый поставщик", SourceSystem = "reception_test", SourceId = supplier, Supplier = true
        }, cancellationToken: token);
        await stock.AddWarehouseAsync(Reference(warehouse), cancellationToken: token);
        await stock.AddProductAsync(Reference(product), cancellationToken: token);
        var invoice = new SubmitInvoiceRequest
        {
            Id = Id(), SupplierReference = Id(), SupplierDocumentNumber = "УПД-тест-1", SupplierId = supplier,
            WarehouseId = warehouse, Lines = { new InvoiceLine { SupplierSku = "sku-1", QuantityMilli = 1401, UnitCostKopecks = 2345 } }
        };
        var post = new PostInvoiceRequest { Id = invoice.Id };
        await ExpectAsync(accountant.SubmitInvoiceAsync(invoice, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        var listed = await desk.SubmitInvoiceAsync(invoice, cancellationToken: token);
        Check((await accountant.GetReceiptAsync(new GetReceiptRequest { Id = invoice.Id }, cancellationToken: token)).Id == invoice.Id,
            "accountant can read the reception");
        await ExpectAsync(accountant.PostInvoiceAsync(post, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        Check(listed.Status == "pending" && listed.EdoStatus == "unsigned_import", "an unsigned invoice enters the pending list");
        Check((await desk.SubmitInvoiceAsync(invoice, cancellationToken: token)).Position == listed.Position, "same invoice is idempotent");
        var collision = invoice.Clone();
        collision.Id = Id();
        await ExpectAsync(desk.SubmitInvoiceAsync(collision, cancellationToken: token).ResponseAsync, StatusCode.AlreadyExists);
        await ExpectAsync(desk.PostInvoiceAsync(post, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);

        await desk.MapSupplierProductAsync(new MapSupplierProductRequest
        {
            SupplierId = supplier, SupplierSku = "sku-1", ProductId = product
        }, cancellationToken: token);
        var detail = await desk.GetReceiptAsync(new GetReceiptRequest { Id = invoice.Id }, cancellationToken: token);
        Check(detail.ProductIds["sku-1"] == product && detail.Lines.Single().QuantityMilli == 1401, "saved mapping and exact quantity");
        var page = await desk.ListReceiptsAsync(new ListReceiptsRequest
        {
            AfterPosition = listed.Position - 1, PageSize = 1
        }, cancellationToken: token);
        Check(page.Receipts.Single().Id == invoice.Id && page.NextPosition == listed.Position, "stable cursor");

        Check((await desk.PostInvoiceAsync(post, cancellationToken: token)).StockDocumentId == invoice.Id, "mapped invoice posts");
        Check((await desk.PostInvoiceAsync(post, cancellationToken: token)).StockDocumentId == invoice.Id, "posting replay");
        Check((await Balance()).QuantityMilli == 1401 && (await Balance()).Lots.Single().UnitCostKopecks == 2345,
            "exactly one stock movement, correct quantity and cost");

        var regulated = invoice.Clone();
        regulated.Id = Id();
        regulated.SupplierReference = Id();
        regulated.Lines[0].RegulatorySystems.Add(RegulatorySystem.Mercury);
        var pendingRegulated = await desk.SubmitInvoiceAsync(regulated, cancellationToken: token);
        Check(pendingRegulated.MercuryStatus == "manual_review_required", "regulated document does not appear cleared");
        await ExpectAsync(desk.PostInvoiceAsync(new PostInvoiceRequest { Id = regulated.Id }, cancellationToken: token).ResponseAsync,
            StatusCode.FailedPrecondition);
        Check((await Balance()).QuantityMilli == 1401, "blocked posting leaves stock unchanged");

        await stock.ReverseDocumentAsync(new ReverseDocumentRequest
        {
            DocumentId = Id(), ReversesDocumentId = invoice.Id
        }, cancellationToken: token);
        var reversed = await desk.GetReceiptAsync(new GetReceiptRequest { Id = invoice.Id }, cancellationToken: token);
        Check(reversed.Status == "reversed" && reversed.StockDocumentId == invoice.Id, "reception reflects stock reversal");
        Check((await desk.PostInvoiceAsync(post, cancellationToken: token)).Status == "reversed"
            && (await Balance()).QuantityMilli == 0, "a repeat cannot repost a reversed receipt");

        // A missing regulatory flag on the supplier invoice cannot override the mapped catalog card.
        var unit = await stock.AddMeasurementUnitAsync(new() { Id = Id(), Name = "Fixture unit", Symbol = "л",
            QuantityDecimals = 3, SourceSystem = "reception_test", SourceId = Id() }, cancellationToken: token);
        await stock.ConfigureProductAsync(new()
        {
            ProductId = product, Profile = new() { UnitId = unit.Id, QuantityKind = ProductQuantityKind.Weighted,
                Alcohol = new() { Kind = "fixture", ProductKindCode = "000", VolumeMilliliters = 1000 } }
        }, cancellationToken: token);
        var unmappedCategory = invoice.Clone();
        unmappedCategory.Id = Id();
        unmappedCategory.SupplierReference = Id();
        await desk.SubmitInvoiceAsync(unmappedCategory, cancellationToken: token);
        await ExpectAsync(desk.PostInvoiceAsync(new() { Id = unmappedCategory.Id }, cancellationToken: token).ResponseAsync,
            StatusCode.FailedPrecondition);
        Check((await Balance()).QuantityMilli == 0 &&
            (await desk.GetReceiptAsync(new() { Id = unmappedCategory.Id }, cancellationToken: token)).StockDocumentId.Length == 0,
            "supplier receipt remains unposted for an alcohol profile alone");
        Console.WriteLine("Reception: role gate, supplier mapping, idempotency, exact stock and regulatory gate passed.");

        async Task<ReceptionDesk.ReceptionDeskClient> Employee(string role)
        {
            var password = Id();
            var user = await new Accounts.AccountsClient(invoker).CreateUserAsync(new CreateUserRequest
            {
                Login = $"rc-{Guid.NewGuid():N}"[..23], Password = password, Roles = { role }
            }, cancellationToken: token);
            return new ReceptionDesk.ReceptionDeskClient(BenchmarkAccess.Authorized(channel,
                await BenchmarkAccess.LoginAsync(channel, address, user.Login, password, token)));
        }

        Task<GetBalanceReply> Balance() => stock.GetBalanceAsync(new GetBalanceRequest
        {
            ProductId = product, WarehouseId = warehouse
        }, cancellationToken: token).ResponseAsync;
    }

    private static string Id() => Guid.CreateVersion7().ToString();
    private static AddReferenceRequest Reference(string id) =>
        new() { Id = id, Name = "Тест приёмки", SourceSystem = "reception_test", SourceId = id };

    private static void Check(bool condition, string expectation)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Reception check failed: " + expectation);
        }
    }

    private static async Task ExpectAsync(Task response, StatusCode code)
    {
        try
        {
            await response;
        }
        catch (RpcException failure) when (failure.StatusCode == code)
        {
            return;
        }
        throw new InvalidOperationException("Expected reception status " + code);
    }
}

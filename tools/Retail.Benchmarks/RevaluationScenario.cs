using Grpc.Core;
using Grpc.Net.Client;
using Retail.Inventory.V1;
using Retail.Audit.V1;

internal static class RevaluationScenario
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

        var product = Reference("Товар для переоценки");
        var second = Reference("Второй товар");
        var warehouse = Reference("Склад переоценки");
        var type = Reference("Розничная цена");
        await stock.AddProductAsync(product, cancellationToken: token);
        await stock.AddProductAsync(second, cancellationToken: token);
        await stock.AddWarehouseAsync(warehouse, cancellationToken: token);
        await commercial.AddPriceTypeAsync(type, cancellationToken: token);
        var receipt = await stock.PostReceiptAsync(new PostReceiptRequest
        {
            DocumentId = NewId(), WarehouseId = warehouse.Id,
            Lines = { new ReceiptLine { ProductId = product.Id, QuantityMilli = 5000, UnitCostKopecks = 100 } }
        }, cancellationToken: token);
        var receiptDocument = await DocumentAsync(receipt.DocumentId);
        Require(receiptDocument.Kind == InventoryDocumentKind.Receipt
            && receiptDocument.Status == InventoryDocumentStatus.Posted && receiptDocument.PostedAtUtc.Length > 0,
            "common status for a warehouse receipt");
        var initialBalance = await SnapshotAsync();
        var vat = new VatRate
        {
            Id = NewId(), Code = "test-" + Guid.NewGuid().ToString("N"), Name = "Ставка для проверки",
            SourceSystem = type.SourceSystem, SourceId = NewId(), Treatment = VatTreatment.Rate,
            RateBasisPoints = 1111, EffectiveFrom = "2035-01-01"
        };
        await commercial.AddVatRateAsync(vat, cancellationToken: token);
        var original = Price(product.Id, 600);
        original.DiscountBasisPoints = 1250;
        await commercial.SetProductPriceAsync(original, cancellationToken: token);
        var document = Revalue(Change(product.Id, 510, original.Id), Change(second.Id, 120));
        await ExpectErrorAsync(commercial.PostRevaluationAsync(document, cancellationToken: token).ResponseAsync,
            StatusCode.FailedPrecondition);
        Require((await QuoteAsync(product.Id)).Price.Equals(original), "failed second line rolls back first price");
        await ExpectErrorAsync(DocumentAsync(document.DocumentId), StatusCode.NotFound);
        var secondPrice = Price(second.Id, 150);
        await commercial.SetProductPriceAsync(secondPrice, cancellationToken: token);
        document.Lines[1].ExpectedPriceId = secondPrice.Id;

        var posts = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => commercial.PostRevaluationAsync(document, cancellationToken: token).ResponseAsync));
        Require(posts.Count(item => !item.Duplicate) == 1, "concurrent identical submissions post once");
        var revision = await RevaluationAsync(document.DocumentId);
        Require(revision.Document.Kind == InventoryDocumentKind.Revaluation && revision.Document.Status == InventoryDocumentStatus.Posted
            && revision.Lines.Count == 2 && revision.Lines[0].PreviousPriceId == original.Id
            && revision.Lines[0].PreviousAmountKopecks == 600 && revision.Lines[0].NewAmountKopecks == 510,
            "posted document and old and new prices");
        var quote = await QuoteAsync(product.Id);
        Require(quote.Price.Id == revision.Lines[0].NewPriceId && quote.Price.AmountKopecks == 510
            && quote.Price.DiscountBasisPoints == 1250 && quote.Price.IncludesVat && quote.VatRate.Id == vat.Id, "new price is effective immediately on the chosen date");
        Require((await QuoteAsync(product.Id, "2035-01-14")).Price.Equals(original)
            && (await QuoteAsync(second.Id)).Price.AmountKopecks == 120, "previous day and second changed product");

        var stale = Revalue(Change(product.Id, 401, original.Id));
        await ExpectErrorAsync(commercial.PostRevaluationAsync(stale, cancellationToken: token).ResponseAsync,
            StatusCode.Aborted);
        var secondRevaluation = Revalue(Change(product.Id, 400, quote.Price.Id));
        await commercial.PostRevaluationAsync(secondRevaluation, cancellationToken: token);
        Require((await QuoteAsync(product.Id)).Price is { AmountKopecks: 400, DiscountBasisPoints: 1250 }, "latest same-day document prevails");
        var reversedFirst = await ReverseAsync(document.DocumentId);
        Require((await QuoteAsync(product.Id)).Price.AmountKopecks == 400
            && (await QuoteAsync(second.Id)).Price.Equals(secondPrice), "older reversal preserves a later change");
        var status = await RevaluationAsync(document.DocumentId);
        Require(status.Document.Status == InventoryDocumentStatus.Reversed && status.Document.ReversedByDocumentId == reversedFirst.DocumentId
            && status.Lines.SequenceEqual(revision.Lines), "reversed document retains its historical prices");
        var reversal = await DocumentAsync(reversedFirst.DocumentId);
        Require(reversal.Status == InventoryDocumentStatus.Posted && reversal.Kind == InventoryDocumentKind.Reversal
            && reversal.ReversesDocumentId == document.DocumentId, "common reversal status and link");
        Require((await commercial.PostRevaluationAsync(document, cancellationToken: token)).Duplicate,
            "retry of a reversed document leaves it reversed");
        await ReverseAsync(secondRevaluation.DocumentId);
        Require((await QuoteAsync(product.Id)).Price.Equals(original) && (await SnapshotAsync()).Equals(initialBalance),
            "price falls back to original and stock is unchanged");
        var auditPage = await audit.ListEntriesAsync(new ListEntriesRequest { AfterPosition = baseline.CheckedEntries },
            cancellationToken: token);
        Require(auditPage.Entries.Count(item => item.Action == "inventory.revaluation_posted"
            && item.SubjectId == document.DocumentId) == 1, "one audit record for the document");
        Console.WriteLine("Revaluation checks passed: dated prices, rollback, concurrent retries, VAT, reversals, status and unchanged stock.");

        ProductPrice Price(string productId, long amount) => new()
        {
            Id = NewId(), ProductId = productId, PriceTypeId = type.Id, SourceSystem = type.SourceSystem, SourceId = NewId(),
            AmountKopecks = amount, VatCode = vat.Code, IncludesVat = true, EffectiveFrom = "2035-01-01"
        };

        PostRevaluationRequest Revalue(params RevaluationLine[] lines)
        {
            var request = new PostRevaluationRequest
            {
                DocumentId = NewId(), PriceTypeId = type.Id, EffectiveFrom = "2035-01-15"
            };
            request.Lines.AddRange(lines);
            return request;
        }

        Task<InventoryDocument> DocumentAsync(string id) =>
            stock.GetDocumentAsync(new GetDocumentRequest { DocumentId = id }, cancellationToken: token).ResponseAsync;

        Task<Revaluation> RevaluationAsync(string id) =>
            commercial.GetRevaluationAsync(new GetDocumentRequest { DocumentId = id }, cancellationToken: token).ResponseAsync;

        Task<GetProductPriceReply> QuoteAsync(string id, string date = "2035-01-15") =>
            commercial.GetProductPriceAsync(new GetProductPriceRequest
            {
                ProductId = id, PriceTypeId = type.Id, AsOf = date
            }, cancellationToken: token).ResponseAsync;

        Task<InventorySnapshot> SnapshotAsync() => stock.GetInventorySnapshotAsync(new GetBalanceRequest
        {
            WarehouseId = warehouse.Id, ProductId = product.Id
        }, cancellationToken: token).ResponseAsync;

        Task<DocumentReply> ReverseAsync(string id) => stock.ReverseDocumentAsync(new ReverseDocumentRequest
        {
            DocumentId = NewId(), ReversesDocumentId = id
        }, cancellationToken: token).ResponseAsync;
    }

    private static RevaluationLine Change(string product, long amount, string expected = "") =>
        new() { ProductId = product, AmountKopecks = amount, ExpectedPriceId = expected };

    private static AddReferenceRequest Reference(string name) =>
        new() { Id = NewId(), Name = name, SourceSystem = "revaluation_test", SourceId = NewId() };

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
            throw new InvalidOperationException($"Revaluation check failed: {description}.");
        }
    }
}

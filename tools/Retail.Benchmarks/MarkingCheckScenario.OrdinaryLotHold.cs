using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Inventory.V1;

internal static partial class MarkingCheckScenario
{
    private static async Task VerifyOrdinaryLotHoldAsync(GrpcChannel channel, Stock.StockClient stock,
        Commercial.CommercialClient commercial, AcceptedPackagesFixture incoming, AddReferenceRequest plain, AddReferenceRequest marked, string priceType, string vat,
        string syntheticCode, CancellationToken token)
    {
        var warehouse = Reference("Fixture: ordinary lots in a prepared mixed basket");
        await stock.AddWarehouseAsync(warehouse,cancellationToken:token);
        const string date = "2032-05-02";
        foreach (var line in new[] { (plain.Id, 1000, "2032-05-01"), (plain.Id, 2000, date) })
        {
            await stock.PostReceiptAsync(new()
            {
                DocumentId = NewId(), WarehouseId = warehouse.Id, Lines = { new ReceiptLine
                {
                    ProductId = line.Item1, QuantityMilli = line.Item2, UnitCostKopecks = 100, ExpirationDate = line.Item3
                } }
            },cancellationToken:token);
        }
        await incoming.ReceiveAsync(warehouse.Id, marked, 8, 100, date, token, "ordinary-expiry-hold");
        var plainPrice = new ProductPrice
        {
            Id = NewId(), ProductId = plain.Id, PriceTypeId = priceType, SourceSystem = warehouse.SourceSystem, SourceId = NewId(),
            VatCode = vat, IncludesVat = true, AmountKopecks = 150, EffectiveFrom = "2000-01-01"
        };
        await commercial.SetProductPriceAsync(plainPrice,cancellationToken:token);
        var markedPrice = await commercial.GetProductPriceAsync(new()
        {
            ProductId = marked.Id, PriceTypeId = priceType, AsOf = date
        },cancellationToken:token);
        var stockRequest = new SyncStockRequest { WarehouseId = warehouse.Id };
        var snapshot = await stock.SyncStockAsync(stockRequest,cancellationToken:token);
        var accounts = new Accounts.AccountsClient(channel);
        var register = NewId();
        var boundAccount = await accounts.LoginAsync(new()
        {
            RegisterId = register, Login = Environment.GetEnvironmentVariable("RetailAdmin__Login")!,
            Password = Environment.GetEnvironmentVariable("RetailAdmin__Password")!
        },cancellationToken:token);
        var bound = new Stock.StockClient(BenchmarkAccess.Authorized(channel,boundAccount));
        var lookup = new ListOrdinaryExpiryLotsRequest
        {
            WarehouseId = warehouse.Id, ProductId = plain.Id, OperationalDate = date,
            InteractionMode = LotExpiryInteractionMode.ManualSelection
        };
        var before = await bound.ListOrdinaryExpiryLotsAsync(lookup,cancellationToken:token);
        Require(before.Lots.Select(lot => lot.FreeQuantityMilli).SequenceEqual(new long[] { 1000, 2000 }),
            "fixture has two individually identifiable ordinary lots before reservation");
        var preparation = new PrepareMarkedSaleRequest
        {
            FiscalDeviceId = NewId(), FiscalShiftId = NewId(),
            Sale = new SubmitRegisterSaleRequest
            {
                RegisterId = register, ReceiptId = NewId(), WarehouseId = warehouse.Id, CacheEpoch = snapshot.CacheEpoch,
                Lines = { new SaleLine { ProductId = plain.Id, QuantityMilli = 2000 },
                    new SaleLine { ProductId = marked.Id, QuantityMilli = 1000 } },
                Pricing = new RegisterSalePricing
                {
                    PriceTypeId = priceType,
                    Lines = { new RegisterSaleLinePricing { ProductId = plain.Id, PriceId = plainPrice.Id, TotalKopecks = 300 },
                        new RegisterSaleLinePricing { ProductId = marked.Id, PriceId = markedPrice.Price.Id, TotalKopecks = 1590 } }
                }
            },
            Marks = { new RegisterMarkingCode { ProductId = marked.Id, DataMatrix = syntheticCode } }
        };
        var prepared = await bound.PrepareMarkedSaleAsync(preparation,cancellationToken:token);
        Require(prepared.AuthorizationId.Length > 0 && prepared.RejectionReason.Length == 0,
            "a synthetic mixed reservation is held by the genuine API");
        try
        {
            var held = await bound.ListOrdinaryExpiryLotsAsync(lookup,cancellationToken:token);
            var partial = held.Lots.Single();
            Require(partial is { FreeQuantityMilli: 1000, Status: StockLotExpiryStatus.DatedNotExpired }
                && partial.LotCode == before.Lots[1].LotCode,
                "list hides the fully held lot and subtracts the partial hold from the other lot");
            await ExpectError(async () => await bound.ResolveOrdinaryExpiryLotAsync(
                OrdinaryExpiryLotScenario.Resolve(lookup,before.Lots[0].LotCode),cancellationToken:token),
                StatusCode.NotFound,"a fully held ordinary lot cannot be resolved as free");
            var finite = await bound.ResolveOrdinaryExpiryLotAsync(
                OrdinaryExpiryLotScenario.Resolve(lookup,partial.LotCode),cancellationToken:token);
            Require(finite.Lot.Equals(partial),"code resolution and exact stocking quantity agree under the hold");
            var countSnapshot = await stock.GetInventorySnapshotAsync(new()
            {
                WarehouseId = warehouse.Id, ProductId = plain.Id
            }, cancellationToken: token);
            var partialLot = countSnapshot.Balance.Lots.Single(lot => lot.ExpirationDate == date);
            var reverseLotReceipt = new ReverseDocumentRequest { DocumentId = NewId(),
                ReversesDocumentId = partialLot.ReceiptDocumentId };
            var backToSupplier = new PostStockReturnRequest { DocumentId = NewId(), OriginalDocumentId = partialLot.ReceiptDocumentId,
                Lines = { new SaleLine { ProductId = plain.Id, QuantityMilli = 2000 } } };
            await ExpectError(async () => await stock.ReverseDocumentAsync(reverseLotReceipt, cancellationToken: token),
                StatusCode.FailedPrecondition, "reversing the original ordinary receipt cannot consume its held quantity");
            await ExpectError(async () => await stock.PostSupplierReturnAsync(backToSupplier, cancellationToken: token),
                StatusCode.FailedPrecondition, "a supplier return cannot consume the held portion of an ordinary lot");
            PostInventoryCountRequest Count(long lot, long actual) => new()
            {
                WarehouseId = warehouse.Id, DocumentId = NewId(), CacheEpoch = countSnapshot.CacheEpoch,
                Lines = { new InventoryCountLine { ProductId = plain.Id, LotId = lot, CountedQuantityMilli = actual,
                    ExpectedRevision = countSnapshot.Revision } }
            };
            await ExpectError(async () => await stock.PostInventoryCountAsync(Count(0, 0), cancellationToken: token),
                StatusCode.FailedPrecondition, "whole-product shortage cannot consume a mixed sale reservation");
            await ExpectError(async () => await stock.PostInventoryCountAsync(Count(partialLot.LotId, 0), cancellationToken: token),
                StatusCode.FailedPrecondition, "exact lot shortage cannot consume the held part");
            Require((await stock.SyncStockAsync(stockRequest,cancellationToken:token)).Equals(snapshot),
                "ordinary lot reads and unconsumed reservation do not alter posted quantities or revisions");
            backToSupplier.Lines[0].QuantityMilli = 1000;
            var supplierReturn = await stock.PostSupplierReturnAsync(backToSupplier, cancellationToken: token);
            await stock.ReverseDocumentAsync(new() { DocumentId = NewId(), ReversesDocumentId = supplierReturn.DocumentId }, cancellationToken: token);
            countSnapshot = await stock.GetInventorySnapshotAsync(new()
            {
                WarehouseId = warehouse.Id, ProductId = plain.Id
            }, cancellationToken: token);
            var exact = await stock.PostInventoryCountAsync(Count(partialLot.LotId, 1000), cancellationToken: token);
            Require((await bound.ListOrdinaryExpiryLotsAsync(lookup,cancellationToken:token)).Lots.Count == 0,
                "an exact count may consume only the free portion despite a hold elsewhere");
            await stock.ReverseDocumentAsync(new() { DocumentId = NewId(), ReversesDocumentId = exact.DocumentId }, cancellationToken: token);
        }
        finally
        {
            await bound.CancelMarkedSaleAsync(new()
            {
                ReceiptId = preparation.Sale.ReceiptId, RegisterId = register, CacheEpoch = snapshot.CacheEpoch,
                FiscalDeviceId = preparation.FiscalDeviceId, FiscalShiftId = preparation.FiscalShiftId, AuthorizationId = prepared.AuthorizationId
            },cancellationToken:token);
        }

        Require((await bound.ListOrdinaryExpiryLotsAsync(lookup,cancellationToken:token)).Equals(before),
            "the read-only quantity reflects release of the existing reservation");
    }
}

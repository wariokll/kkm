#if OFFICE_SMOKE
using Grpc.Core;
using Retail.Inventory.V1;
using Xunit;

namespace Retail.BackOffice.Desktop.Tests;

public sealed class RevaluationCompatibilityLiveTests
{
    [Fact]
    public async Task CurrentOfficeMatchesServerGuaranteeAndNeverFallsBackForDiscountedDrafts()
    {
        Assert.Equal("empty-test-db", Environment.GetEnvironmentVariable("OFFICE_FIXTURE"));
        var mode = Environment.GetEnvironmentVariable("OFFICE_REVALUATION_FIXTURE");
        Assert.Contains(mode, new[] { "current", "legacy" });
        var current = mode == "current";
        await using var client = new OfficeClient("http://127.0.0.1:" + Environment.GetEnvironmentVariable("JournalPort"));
        await client.LoginAsync(Environment.GetEnvironmentVariable("RetailAdmin__Login")!, Environment.GetEnvironmentVariable("RetailAdmin__Password")!);
        Assert.Empty((await client.StockApi.ListWarehousesAsync(new(), client.Call)).Warehouses);
        static string Id() => Guid.CreateVersion7().ToString();
        AddReferenceRequest Ref() => new() { Id = Id(), Name = "Synthetic revaluation", SourceSystem = "compat", SourceId = Id() };
        var type = Ref();
        await client.Pricing.AddPriceTypeAsync(type, client.Call);
        var vat = new VatRate { Id = Id(), Code = "test", Name = "Fixture", SourceSystem = "compat", SourceId = Id(),
            EffectiveFrom = "2000-01-01", Treatment = VatTreatment.Rate, RateBasisPoints = 2000 };
        await client.Pricing.AddVatRateAsync(vat, client.Call);
        foreach (var discount in new[] { 0, 1250 })
        {
            var product = Ref();
            product.Barcode = discount == 0 ? "2000000000015" : "2000000000022";
            await client.StockApi.AddProductAsync(product, client.Call);
            var prior = new ProductPrice { Id = Id(), ProductId = product.Id, PriceTypeId = type.Id,
                SourceSystem = "compat", SourceId = Id(), AmountKopecks = 1000, VatCode = vat.Code,
                EffectiveFrom = "2000-01-01", DiscountBasisPoints = discount };
            await client.Pricing.SetProductPriceAsync(prior, client.Call);
            var input = new DraftInput(Operation.Revalue, "", "", type.Id, "", product.Barcode + ";12.34");
            var date = new Draft(input).Revalue.EffectiveFrom;
            Task<GetProductPriceReply> Quote() => client.Pricing.GetProductPriceAsync(new()
                { ProductId = product.Id, PriceTypeId = type.Id, AsOf = date }, client.Call).ResponseAsync;
            var quote = await Quote();
            Assert.Equal(current, quote.SupportsDiscountPreservingRevaluation);
            if (!current && discount != 0)
            {
                await Assert.ThrowsAsync<FormatException>(() => client.PrepareAsync(input));
                // Simulate a previously checked draft routed to a downgraded server after preview.
                var cached = new Draft(input);
                quote.SupportsDiscountPreservingRevaluation = true;
                cached.Add(Scan.Read(input.Rows, input.Kind).Single(), new() { Id = product.Id }, quote: quote);
                var refusal = await Assert.ThrowsAsync<FormatException>(() => client.PostAsync(cached));
                Assert.Equal(StatusCode.Unimplemented, Assert.IsType<RpcException>(refusal.InnerException).StatusCode);
                Assert.Equal(prior, (await Quote()).Price);
                continue;
            }

            var draft = await client.PrepareAsync(input);
            Assert.Equal(discount != 0, draft.RequiresDiscountPreservation);
            Assert.False((await client.PostAsync(draft)).Duplicate);
            Assert.True((await client.PostAsync(draft)).Duplicate);
            var result = (await Quote()).Price;
            Assert.Equal(1234, result.AmountKopecks);
            Assert.Equal(discount, result.DiscountBasisPoints);
        }
    }
}
#endif

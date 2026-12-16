using Retail.Access.V1;
using Google.Protobuf;
using Retail.Inventory.V1;
using Xunit;

namespace Retail.Register.Tests;

public sealed partial class SynchronizationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestrictedSaleRequiresFreshCheckAndReplaysOriginalEvidence(bool card)
    {
        var fixture = new Fixture { Alcohol = true };
        var token = CancellationToken.None;
        using var session = await fixture.OpenAsync();
        var cache = new StockCache(_file);
        await session.SyncCatalogAsync(cache, token);
        var device = new CashFiscalEmulator(_fiscalFile);
        await device.OpenShiftAsync(Guid.CreateVersion7(), new FiscalOperator(Guid.Parse(session.User.Id), session.User.Login), token);
        var basket = new SaleBasket(cache, session.Origin, fixture.PriceType, new DateOnly(2026, 1, 1), fixture.Warehouse);
        basket.AddBarcode(Barcode, 1000);
        Assert.True(basket.RequiresAgeCheck);
        var terminalFile = _file + ".age-card";
        var terminal = new CardTerminalEmulator(terminalFile);
        try
        {
            await Blocked();
            var other = new User { Id = Guid.NewGuid().ToString(), Login = "second", Roles = { "cashier" } };
            basket.CheckAgeDocument(other, true);
            await Blocked();
            var verified = await basket.CheckMaxAgeAsync(session.User, new MaxAgeEmulator(), "TEST:18+", token);
            Assert.Equal(AgeDecision.Adult, verified.Decision);
            var expired = Assert.Throws<CashPaymentException>(() =>
                basket.RequireAgeCheck(verified, session.User.Id, true, verified.CheckedAt.AddMinutes(2)));
            Assert.Equal(CashPaymentError.AgeVerificationRequired, expired.Error);
            basket.SetQuantity(basket.Lines[0].Product.Id, 2000);
            await Blocked();
            var valid = await basket.CheckMaxAgeAsync(session.User, new MaxAgeEmulator(), "TEST:18+", token);
            var receipt = await Pay();
            Assert.Equal(valid, receipt.AgeVerification);
            cache = new StockCache(_file);
            Assert.Equal(valid, cache.FindCashReceipt(receipt.Id)!.AgeVerification);
            Assert.Equal(valid, cache.LastAgeCheck(session.Origin, receipt.Id));
            Assert.Equal(valid, (await Pay()).AgeVerification);
            var expected = receipt.ToSaleRequest();
            Assert.Equal(valid.AttemptId.ToString(), expected.AgeEvidence.AttemptId);
            Assert.Equal(valid.CheckedAt.ToUnixTimeMilliseconds(), expected.AgeEvidence.CheckedAtUnixMs);
            Assert.Equal(RegisterAgeMethod.MaxEmulator, expected.AgeEvidence.Method);
            Assert.Equal(expected, cache.FindCashReceipt(receipt.Id)!.ToSaleRequest());
            var legacy = receipt with { IncludeAgeEvidenceInSync = false };
            var legacyJson = System.Text.Json.JsonSerializer.Serialize(legacy);
            Assert.DoesNotContain(nameof(CashReceipt.IncludeAgeEvidenceInSync), legacyJson);
            var restored = System.Text.Json.JsonSerializer.Deserialize<CashReceipt>(legacyJson)!;
            Assert.Equal(valid, restored.AgeVerification);
            Assert.Null(restored.ToSaleRequest().AgeEvidence);
            expected.AgeEvidence = null;
            Assert.Equal(expected.ToByteArray(), restored.ToSaleRequest().ToByteArray());
            Assert.Equal(1, cache.ReadCashQueue(session.Origin, session.User.Id).Pending);
        }
        finally
        {
            File.Delete(terminalFile);
        }

        async Task<CashReceipt> Pay() => card
            ? (await cache.PayByCardAsync(basket, fixture.Warehouse, session.User, device, terminal, token)).Receipt!
            : await cache.SaveCashSaleAsync(basket, fixture.Warehouse, session.User, 500, device, token);

        async Task Blocked()
        {
            Assert.Equal(CashPaymentError.AgeVerificationRequired, (await Assert.ThrowsAsync<CashPaymentException>(Pay)).Error);
            Assert.Null(cache.FindCashReceipt(basket.ReceiptId));
            Assert.Null(cache.FindPendingCardSale(session.Origin, session.User.Id));
        }
    }

    [Fact]
    public async Task AgeDenialAndMalformedScanCannotBeApprovedManually()
    {
        var fixture = new Fixture { Alcohol = true };
        using var session = await fixture.OpenAsync();
        var cache = new StockCache(_file);
        var token = CancellationToken.None;
        await session.SyncCatalogAsync(cache, token);
        var basket = new SaleBasket(cache, session.Origin, fixture.PriceType, new DateOnly(2026, 1, 1));
        basket.AddBarcode(Barcode, 1000);
        var provider = new MaxAgeEmulator();
        var bad = await basket.CheckMaxAgeAsync(session.User, provider, "not-a-code", token);
        Assert.Equal(AgeDecision.Invalid, bad.Decision);
        Assert.Throws<CashPaymentException>(() => basket.CheckAgeDocument(session.User, true));
        var denied = await basket.CheckMaxAgeAsync(session.User, provider, "TEST:MINOR", token);
        Assert.Equal(AgeDecision.Denied, denied.Decision);
        Assert.Throws<CashPaymentException>(() => basket.CheckAgeDocument(session.User, true));
        Assert.Equal(denied, new StockCache(_file).LastAgeCheck(session.Origin, basket.ReceiptId));
        Assert.Null(cache.FindCashReceipt(basket.ReceiptId));
    }

    [Fact]
    public async Task FailedMaxAllowsOnlyExplicitDocumentFallbackAndLateResultCannotApproveAnotherBasket()
    {
        var fixture = new Fixture { Alcohol = true };
        using var session = await fixture.OpenAsync();
        var cache = new StockCache(_file);
        var token = CancellationToken.None;
        await session.SyncCatalogAsync(cache, token);
        var basket = new SaleBasket(cache, session.Origin, fixture.PriceType, new DateOnly(2026, 1, 1));
        basket.AddBarcode(Barcode, 1000);
        var delayed = new DelayedProvider();
        var attempt = basket.CheckMaxAgeAsync(session.User, delayed, "opaque", token);
        basket.Clear();
        basket.AddBarcode(Barcode, 1000);
        delayed.Response.SetResult(AgeDecision.Adult);
        await Assert.ThrowsAsync<CashPaymentException>(() => attempt);
        Assert.Null(cache.LastAgeCheck(session.Origin, basket.ReceiptId));
        var failure = await basket.CheckMaxAgeAsync(session.User, new MaxAgeEmulator(), "TEST:OFFLINE", token);
        Assert.Equal(AgeDecision.Unavailable, failure.Decision);
        var device = new CashFiscalEmulator(_fiscalFile);
        await device.OpenShiftAsync(Guid.CreateVersion7(), new FiscalOperator(Guid.Parse(session.User.Id), session.User.Login), token);
        Assert.Equal(CashPaymentError.AgeVerificationRequired, (await Assert.ThrowsAsync<CashPaymentException>(() =>
            cache.SaveCashSaleAsync(basket, fixture.Warehouse, session.User, 500, device, token))).Error);
        var approval = basket.CheckAgeDocument(session.User, true);
        var paid = await cache.SaveCashSaleAsync(basket, fixture.Warehouse, session.User, 500, device, token);
        Assert.Equal(AgeMethod.Document, approval.Method);
        Assert.Equal(approval, paid.AgeVerification);
    }

    private sealed class DelayedProvider : IMaxAgeProvider
    {
        public readonly TaskCompletionSource<AgeDecision> Response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<AgeDecision> CheckAsync(Guid attemptId, string scan, CancellationToken token) => Response.Task;
    }
}

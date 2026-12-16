using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Retail.Register.Tests;

public sealed partial class SynchronizationTests
{
    [Fact]
    public async Task CashPricingIsReportedForNewReceiptWithoutChangingLegacyReplay()
    {
        var fixture = new Fixture();
        var token = CancellationToken.None;
        using var session = await fixture.OpenAsync();
        var cache = new StockCache(_file);
        await session.SyncCatalogAsync(cache, token);
        var device = new CashFiscalEmulator(_fiscalFile);
        await device.OpenShiftAsync(Guid.CreateVersion7(),
            new FiscalOperator(Guid.Parse(session.User.Id), session.User.Login), token);
        var basket = new SaleBasket(cache, session.Origin, fixture.PriceType, new DateOnly(2026, 1, 1), fixture.Warehouse);
        basket.AddBarcode(Barcode, 1000);

        var receipt = await cache.SaveCashSaleAsync(basket, fixture.Warehouse, session.User, 500, device, token);
        Assert.True(receipt.IncludeCashPricing);
        Assert.Equal(receipt.TotalKopecks, receipt.ToSaleRequest().Pricing.Lines.Single().TotalKopecks);
        var reloaded = new StockCache(_file);
        Assert.True(reloaded.FindCashReceipt(receipt.Id)!.IncludeCashPricing);
        Assert.Equal(receipt.ToSaleRequest(), (await reloaded.SaveCashSaleAsync(basket,
            fixture.Warehouse, session.User, 500, device, token)).ToSaleRequest());

        var legacy = receipt with { IncludeCashPricing = false };
        var legacyPayload = JsonSerializer.Serialize(legacy);
        Assert.DoesNotContain("IncludeCashPricing", legacyPayload);
        var replay = JsonSerializer.Deserialize<CashReceipt>(legacyPayload)!;
        Assert.False(replay.IncludeCashPricing);
        Assert.Null(replay.ToSaleRequest().Pricing);

        // Seed the previous on-disk contract, then exercise the public payment path again.
        var eventBefore = legacy.ToSaleRequest().ToByteArray();
        var digestBefore = SHA256.HashData(eventBefore);
        using var store = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _file,
            // A pooled handle keeps the temporary database locked during cleanup on Windows.
            Pooling = false
        }.ToString());
        store.Open();
        using (var seed = store.CreateCommand())
        {
            seed.CommandText = "UPDATE cash_sale SET receipt = $receipt, event = $event, event_sha256 = $sha WHERE receipt_id = $id;";
            seed.Parameters.AddWithValue("$receipt", JsonSerializer.SerializeToUtf8Bytes(legacy));
            seed.Parameters.AddWithValue("$event", eventBefore);
            seed.Parameters.AddWithValue("$sha", digestBefore);
            seed.Parameters.AddWithValue("$id", legacy.Id.ToString());
            Assert.Equal(1, seed.ExecuteNonQuery());
        }

        Assert.False((await new StockCache(_file).SaveCashSaleAsync(basket,
            fixture.Warehouse, session.User, 500, device, token)).IncludeCashPricing);
        using var read = store.CreateCommand();
        read.CommandText = "SELECT event, event_sha256 FROM cash_sale WHERE receipt_id = $id;";
        read.Parameters.AddWithValue("$id", legacy.Id.ToString());
        using var row = read.ExecuteReader();
        Assert.True(row.Read());
        Assert.Equal(eventBefore, row.GetFieldValue<byte[]>(0));
        Assert.Equal(digestBefore, row.GetFieldValue<byte[]>(1));
    }
}

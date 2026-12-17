using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Microsoft.Data.Sqlite;
using Retail.Access.V1;
using Retail.Inventory.V1;
using Xunit;

namespace Retail.Register.Tests;

public sealed partial class SynchronizationTests : IDisposable
{
    private const string Address = "http://127.0.0.1:5080";
    private const string Barcode = "2000000000123";
    private readonly string _file = Path.GetTempFileName();
    private readonly string _fiscalFile = Path.GetTempFileName();

    [Theory]
    [InlineData(-1)]
    [InlineData(StockCache.CurrentSchemaVersion + 1)]
    public void RefuseUnsupportedCashierCacheBeforeWriting(int version)
    {
        var connectionString = new SqliteConnectionStringBuilder { DataSource = _file, Pooling = false }.ToString();
        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            using var seed = connection.CreateCommand();
            seed.CommandText = $"""
                CREATE TABLE data_from_other_release (value TEXT NOT NULL);
                INSERT INTO data_from_other_release VALUES ('preserve me');
                PRAGMA user_version = {version};
                """;
            seed.ExecuteNonQuery();
        }

        var before = File.ReadAllBytes(_file);
        var failure = Assert.Throws<UnsupportedStockCacheSchemaException>(() => new StockCache(_file));
        Assert.Equal(version, failure.Version);
        Assert.Equal(before, File.ReadAllBytes(_file));
    }

    [Fact]
    public async Task CorruptStockPageLeavesBalanceAndCursorAndRetriesTheSamePage()
    {
        var fixture = new Fixture();
        using var session = await fixture.OpenAsync();
        var cache = new StockCache(_file);
        await session.SyncAsync(cache, fixture.Warehouse, CancellationToken.None);
        var lastSync = cache.LastSync(session.Origin, fixture.Warehouse);
        Assert.Equal(1000, Balance());

        fixture.Revision = 2;
        fixture.BadStock = 2;
        await Assert.ThrowsAsync<SynchronizationIntegrityException>(() =>
            session.SyncAsync(cache, fixture.Warehouse, CancellationToken.None));
        Assert.Equal(lastSync, cache.LastSync(session.Origin, fixture.Warehouse));
        Assert.Equal(1000, Balance());
        Assert.Equal(new long[] { 0, 1, 1 }, fixture.StockCursors);

        fixture.BadStock = 1;
        await session.SyncAsync(cache, fixture.Warehouse, CancellationToken.None);
        Assert.Equal(0, Balance());
        Assert.Equal(new long[] { 0, 1, 1, 1, 1 }, fixture.StockCursors);

        long Balance() => Assert.Single(cache.Find(session.Origin, fixture.Warehouse, Barcode)).QuantityMilli;
    }

    [Fact]
    public async Task CorruptCatalogResetPreservesPublishedCatalog()
    {
        var fixture = new Fixture();
        using var session = await fixture.OpenAsync();
        var cache = new StockCache(_file);
        await session.SyncCatalogAsync(cache, CancellationToken.None);
        Assert.Equal("Test product", cache.FindCatalogProduct(session.Origin, Barcode)!.Name);
        Assert.Equal("Test product", Assert.Single(cache.FindCatalogStock(session.Origin, fixture.Warehouse, "PRODUCT")).Name);

        fixture.Epoch = Guid.NewGuid().ToString();
        fixture.ProductName = "Молоко свежее";
        fixture.BadCatalog = 2;
        await Assert.ThrowsAsync<SynchronizationIntegrityException>(() => session.SyncCatalogAsync(cache, CancellationToken.None));
        Assert.True(cache.HasCatalog(session.Origin));
        Assert.Equal("Test product", cache.FindCatalogProduct(session.Origin, Barcode)!.Name);
        Assert.Equal("Test product", Assert.Single(cache.FindCatalogStock(session.Origin, fixture.Warehouse, "PRODUCT")).Name);
        Assert.Equal(new long[] { 0, 5, 5 }, fixture.CatalogCursors);

        await session.SyncCatalogAsync(cache, CancellationToken.None);
        Assert.Equal("Молоко свежее", cache.FindCatalogProduct(session.Origin, Barcode)!.Name);
        Assert.Equal("Молоко свежее", Assert.Single(cache.FindCatalogStock(session.Origin, fixture.Warehouse, "ЛОКО")).Name);
        Assert.Empty(cache.FindCatalogStock(session.Origin, fixture.Warehouse, "PRODUCT"));
        Assert.Equal(new long[] { 0, 5, 5, 5, 0 }, fixture.CatalogCursors);
    }

    [Fact]
    public async Task CatalogPagingCanReachProductsBeyondFirstForty()
    {
        using var fixture = new Fixture { ExtraProducts = 45 };
        using var session = await fixture.OpenAsync();
        var cache = new StockCache(_file);
        await session.SyncCatalogAsync(cache, CancellationToken.None);

        Assert.Equal(40, cache.FindCatalogStock(session.Origin, fixture.Warehouse, "").Count);
        var later = cache.FindCatalogStock(session.Origin, fixture.Warehouse, "", 40, 21);
        Assert.Equal(6, later.Count);
        Assert.Equal("Extra product 40", later[0].Name);
        Assert.Equal("Test product", later[^1].Name);
        Assert.Empty(cache.FindCatalogStock(session.Origin, fixture.Warehouse, "", 60, 21));
        Assert.Single(cache.FindCatalogStock(session.Origin, fixture.Warehouse, Barcode));
        Assert.Throws<ArgumentOutOfRangeException>(() => cache.FindCatalogStock(session.Origin, fixture.Warehouse, "", 0, 101));
    }

    [Fact]
    public async Task CorruptReceiptAcknowledgementKeepsMigratedOutboxUntilTheOriginalReceiptIsConfirmed()
    {
        var fixture = new Fixture();
        var token = CancellationToken.None;
        using var session = await fixture.OpenAsync();
        var cache = new StockCache(_file);
        await session.SyncCatalogAsync(cache, token);
        var device = new CashFiscalEmulator(_fiscalFile);
        await device.OpenShiftAsync(Guid.CreateVersion7(), new FiscalOperator(Guid.Parse(session.User.Id), session.User.Login), token);
        var basket = new SaleBasket(cache, session.Origin, fixture.PriceType, new DateOnly(2026, 1, 1));
        basket.AddBarcode(Barcode, 1000);
        var receipt = await cache.SaveCashSaleAsync(basket, fixture.Warehouse, session.User, 500, device, token);
        var fiscalPending = Assert.Single(cache.ReadReceiptQueuePage(session.Origin, session.User).OwnReceipts);
        Assert.Equal(receipt.Id, fiscalPending.ReceiptId);
        Assert.Equal(receipt.CreatedAt.ToUnixTimeMilliseconds(), fiscalPending.CreatedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(QueuedReceiptStage.AwaitingFiscalConfirmation, fiscalPending.Stage);
        await cache.FiscalizePendingCashSalesAsync(session.Origin, session.User.Id, device, token);
        Assert.Equal(QueuedReceiptStage.AwaitingServer,
            Assert.Single(cache.ReadReceiptQueuePage(session.Origin, session.User).OwnReceipts).Stage);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _file, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                DROP TABLE pending_card_sale;
                ALTER TABLE cash_sale DROP COLUMN event_sha256;
                DROP INDEX cash_queue_rejected;
                ALTER TABLE cash_sale DROP COLUMN queue_created_at_utc_ms;
                DROP INDEX cached_catalog_name;
                ALTER TABLE cached_catalog DROP COLUMN search_name;
                ALTER TABLE pending_catalog DROP COLUMN search_name;
                PRAGMA user_version=8;
                """;
            command.ExecuteNonQuery();
        }
        cache = new StockCache(_file);
        Assert.Equal("Test product", Assert.Single(cache.FindCatalogStock(session.Origin, fixture.Warehouse, "PRODUCT")).Name);

        fixture.BadReceipt = 2;
        await Assert.ThrowsAsync<SynchronizationIntegrityException>(() => session.FlushCashSalesAsync(cache, token));
        Assert.Equal(1, cache.ReadCashQueue(session.Origin, session.User.Id).Pending);
        Assert.NotNull(cache.FindFiscalConfirmation(receipt.Id));
        Assert.Null(cache.FindCashBonusDelta(receipt.Id));
        await session.FlushCashSalesAsync(cache, token);
        Assert.Equal(0, cache.ReadCashQueue(session.Origin, session.User.Id).Pending);
        Assert.Equal(5, cache.FindCashBonusDelta(receipt.Id));
        Assert.Equal(3, fixture.SubmittedHashes.Count);
        Assert.All(fixture.SubmittedHashes, checksum => Assert.Equal(fixture.SubmittedHashes[0], checksum));
    }

    public void Dispose()
    {
        File.Delete(_file);
        File.Delete(_fiscalFile);
    }

    private sealed class Fixture : HttpMessageHandler
    {
        private readonly string _product = Guid.CreateVersion7().ToString();
        private readonly string _price = Guid.CreateVersion7().ToString();
        public readonly string Warehouse = Guid.CreateVersion7().ToString();
        public readonly string PriceType = Guid.CreateVersion7().ToString();
        public string Epoch = Guid.NewGuid().ToString();
        public bool Alcohol;
        public string ProductName = "Test product";
        public int ExtraProducts;
        public long Revision = 1;
        public int BadStock;
        public int BadCatalog;
        public int BadReceipt;
        public List<long> StockCursors { get; } = [];
        public List<long> CatalogCursors { get; } = [];
        public List<byte[]> SubmittedHashes { get; } = [];

        public Task<RegisterSession> OpenAsync() => RegisterSession.SignInCoreAsync(Address, "cashier", "fixture-password",
            null, CancellationToken.None, this);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var frame = await request.Content!.ReadAsByteArrayAsync(token);
            var payload = frame[5..];
            IMessage reply = request.RequestUri!.Segments[^1] switch
            {
                "Login" => new Session
                {
                    Token = "fixture",
                    User = new User { Id = Guid.CreateVersion7().ToString(), Login = "cashier", Roles = { "cashier" } },
                    SyncChecksumVersion = 1
                },
                "SyncStock" => Stock(SyncStockRequest.Parser.ParseFrom(payload), payload),
                "SyncCatalog" => Catalog(SyncCatalogRequest.Parser.ParseFrom(payload), payload),
                "SubmitRegisterSale" => Receipt(request, payload),
                _ => throw new InvalidOperationException("Unexpected gRPC method.")
            };
            var message = reply.ToByteArray();
            var response = new byte[5 + message.Length];
            BinaryPrimitives.WriteInt32BigEndian(response.AsSpan(1), response.Length - 5);
            message.CopyTo(response, 5);
            var result = new HttpResponseMessage(HttpStatusCode.OK) { Version = HttpVersion.Version20, Content = new ByteArrayContent(response) };
            result.Content.Headers.ContentType = new("application/grpc");
            result.TrailingHeaders.Add("grpc-status", "0");
            return result;
        }

        private SyncStockReply Stock(SyncStockRequest request, byte[] payload)
        {
            Assert.True(request.RequireChecksum);
            StockCursors.Add(request.AfterRevision);
            var reply = new SyncStockReply { CacheEpoch = Epoch, NextRevision = Revision };
            if (request.AfterRevision < Revision)
            {
                reply.Items.Add(new StockItem { ProductId = _product, Name = ProductName, Barcode = Barcode, QuantityMilli = Revision == 1 ? 1000 : 0 });
            }
            reply.ChecksumSha256 = Hash("retail.sync.stock.v1\0", payload, reply);
            if (BadStock-- > 0)
            {
                reply.Items[0].QuantityMilli = 99999;
            }
            return reply;
        }

        private SyncCatalogReply Catalog(SyncCatalogRequest request, byte[] payload)
        {
            Assert.True(request.RequireChecksum);
            CatalogCursors.Add(request.AfterRevision);
            var reply = new SyncCatalogReply { CacheEpoch = Epoch, NextRevision = request.AfterRevision };
            if (request.CacheEpoch.Length != 0 && request.CacheEpoch != Epoch)
            {
                reply.ResetRequired = true;
            }
            else if (request.AfterRevision < 5)
            {
                reply.NextRevision = 5 + ExtraProducts;
                reply.Changes.Add(new CatalogChange { Product = new ProductDetails { Id = _product, Name = ProductName, EgaisAlcohol = Alcohol, PrimaryBarcode = Barcode } });
                reply.Changes.Add(new CatalogChange
                {
                    Barcode = new CatalogBarcode { ProductId = _product, Barcode = new ProductBarcode { Value = Barcode } }
                });
                reply.Changes.Add(new CatalogChange { PriceType = new PriceType { Id = PriceType, Name = "Retail" } });
                reply.Changes.Add(new CatalogChange
                {
                    Price = new ProductPrice
                    {
                        Id = _price, ProductId = _product, PriceTypeId = PriceType, AmountKopecks = 250,
                        IncludesVat = true, VatCode = "VAT", EffectiveFrom = "2020-01-01"
                    }
                });
                reply.Changes.Add(new CatalogChange
                {
                    VatRate = new VatRate { Id = Guid.CreateVersion7().ToString(), Code = "VAT", EffectiveFrom = "2020-01-01",
                        RateBasisPoints = 1000, Treatment = VatTreatment.Rate }
                });
            }
            if (request.AfterRevision < 5 && !reply.ResetRequired)
            {
                for (int index = 0; index < ExtraProducts; index++)
                    reply.Changes.Add(new CatalogChange
                    {
                        Product = new ProductDetails { Id = Guid.CreateVersion7().ToString(), Name = $"Extra product {index:D2}" }
                    });
            }
            reply.ChecksumSha256 = Hash("retail.sync.catalog.v1\0", payload, reply);
            if (BadCatalog-- > 0)
            {
                reply.ChecksumSha256 = ByteString.Empty;
            }
            return reply;
        }

        private SubmitRegisterSaleReply Receipt(HttpRequestMessage request, byte[] payload)
        {
            var checksum = SHA256.HashData(payload);
            var header = Assert.Single(request.Headers.GetValues("retail-receipt-sha256-bin"));
            Assert.Equal(checksum, Convert.FromBase64String(header));
            SubmittedHashes.Add(checksum);
            var sale = SubmitRegisterSaleRequest.Parser.ParseFrom(payload);
            var reply = new SubmitRegisterSaleReply
            {
                DocumentId = sale.ReceiptId, JournalSequence = 12, Duplicate = SubmittedHashes.Count > 1, BonusDeltaKopecks = 5
            };
            reply.ChecksumSha256 = Hash("retail.sync.receipt-ack.v1\0", checksum, reply);
            if (BadReceipt-- > 0)
            {
                reply.BonusDeltaKopecks = 6;
            }
            return reply;
        }

        private static ByteString Hash(string domain, byte[] request, IMessage reply)
        {
            using var stream = new MemoryStream();
            stream.Write(Encoding.ASCII.GetBytes(domain));
            foreach (var part in new[] { request, reply.ToByteArray() })
            {
                stream.Write(BitConverter.GetBytes(IPAddress.HostToNetworkOrder(part.Length)));
                stream.Write(part);
            }
            return ByteString.CopyFrom(SHA256.HashData(stream.ToArray()));
        }
    }
}

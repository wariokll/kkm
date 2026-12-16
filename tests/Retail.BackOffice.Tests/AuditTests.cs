using System.IO.Compression;
using System.Xml.Linq;
using Retail.Inventory.V1;
using Xunit;

namespace Retail.BackOffice.Tests;

public sealed class AuditTests
{
    private static readonly OpeningLot First = new("0001", "Мука", "02000001", "кг", "A", 1250, 1599, "2027-01-31", "обычный");
    private static readonly OpeningLot Second = First with { Lot = "B" };
    private static readonly OpeningPackage Package = new(1, Guid.CreateVersion7(), "1c", Guid.CreateVersion7(), [First,Second]);

    [Fact]
    public void RemovesOnlyExactCopiesAndPreservesOrder()
    {
        var changed = First with { QuantityMilli = First.QuantityMilli + 1 };
        var original = Package with { Lots = [First, Second, First, changed] };
        var clean = OpeningQuality.RemoveExactCopies(original, out var removed);
        Assert.Equal(1,removed);
        Assert.Equal(new[] { First, Second, changed }, clean.Lots);
        Assert.Equal(4,original.Lots.Length);
        Assert.Contains(clean.Errors(), error => error.Contains("повтор"));
    }

    [Fact]
    public async Task RehearsalAndRepeatedRollbackAreIdempotent()
    {
        var stock = new Fixture();
        var job = new OpeningAudit(stock,Package);
        Assert.Equal(0, await job.RollbackAsync(apply: false));
        Assert.Empty(stock.Reversals);
        Assert.Equal(0, await job.RollbackAsync(apply: true));
        Assert.Equal(2,stock.Reversals.Count);
        Assert.All(await job.PlanAsync(), row => Assert.Equal(RollbackStatus.AlreadyReversed,row.Status));
        Assert.Equal(0, await job.RollbackAsync(apply: true));
        Assert.Equal(2, stock.Reversals.Count);
    }

    [Fact]
    public async Task ChangedLotBlocksWholeRollback()
    {
        var stock = new Fixture();
        stock.Balance.Lots[1].QuantityMilli--;
        var job = new OpeningAudit(stock,Package);
        Assert.Equal(new[] { RollbackStatus.Ready, RollbackStatus.Blocked }, (await job.PlanAsync()).Select(r => r.Status));
        Assert.Equal(3,await job.RollbackAsync(apply: true));
        Assert.Empty(stock.Reversals);
    }

    [Fact]
    public async Task DetectsUnlistedProductAndMovingSnapshot()
    {
        var stock = new Fixture();
        stock.Stock.Add(new StockItem { ProductId = Guid.CreateVersion7().ToString(), Name = "Лишний", QuantityMilli = 2000 });
        stock.ConcurrentMovement = true;
        var job = new OpeningAudit(stock,Package);
        var directory = Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString());
        try
        {
            Assert.Equal(3, await job.ReconcileAsync(directory));
            Assert.Contains("Нет в пакете, но есть остаток", File.ReadAllText(Path.Combine(directory,"Номенклатура.csv")));
            Assert.Contains("Были изменения", File.ReadAllText(Path.Combine(directory,"Итог.csv")));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory,true); }
    }

    [Fact]
    public void AllocationUsesReceiptTotalWhenOrdinaryPricingDroppedLineBonuses()
    {
        var p1 = Guid.CreateVersion7();
        var p2 = Guid.CreateVersion7();
        var sale = new SubmitRegisterSaleRequest
        {
            BonusCard = new RegisterBonusCard { PaymentKopecks = 17 },
            Pricing = new RegisterSalePricing
            {
                Lines =
                {
                    new RegisterSaleLinePricing { ProductId = p1.ToString(), TotalKopecks = 101 },
                    new RegisterSaleLinePricing { ProductId = p2.ToString(), TotalKopecks = 100 }
                }
            },
            Lines =
            {
                new SaleLine { ProductId = p1.ToString(), QuantityMilli = 2000 },
                new SaleLine { ProductId = p2.ToString(), QuantityMilli = 2000 }
            }
        };
        Assert.Equal(92m,Reports.NetLine(sale,null,p1,0));
        Assert.Equal(92m,Reports.NetLine(sale,null,p2,0));
        var refund = new SubmitRegisterReturnRequest { Lines =
        {
            new SaleLine { ProductId = p1.ToString(), QuantityMilli = 1000 },
            new SaleLine { ProductId = p2.ToString(), QuantityMilli = 1000 }
        }};
        Assert.Equal(92m,Reports.NetLine(sale,refund,p1,0)+Reports.NetLine(sale,refund,p1,1000));
        Assert.Equal(92m,Reports.NetLine(sale,refund,p2,0)+Reports.NetLine(sale,refund,p2,1000));
        Assert.Null(Reports.NetLine(sale,refund,p2,2000));
    }

    [Fact]
    public void SingleItemReturnDoesNotGuessHistoricalPrice()
    {
        var product = Guid.CreateVersion7();
        var refund = new SubmitRegisterReturnRequest
        {
            TotalKopecks = 75, BonusPaymentKopecks = 15,
            Lines = { new SaleLine { ProductId = product.ToString(), QuantityMilli = 1000 } }
        };
        Assert.Equal(60m,Reports.NetLine(new(),refund,product,0));
        Assert.Null(Reports.NetLine(new(),refund,Guid.CreateVersion7(),0));
    }

    [Fact]
    public void WorkbookPreservesDateNumericPrecisionAndLeadingZeroes()
    {
        var directory = Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString());
        var sheet = new Sheet("Лист", ["Дата", "Сумма, ₽", "Код", "Большое число"]);
        sheet.Add(new DateOnly(2026,12,16), 1.01234m, "000012", 9876543210987654L);
        try
        {
            Export.Write(directory, [sheet]);
            using var book = ZipFile.OpenRead(Path.Combine(directory,"Отчёты.xlsx"));
            Assert.NotNull(book.GetEntry("xl/styles.xml"));
            using var xml = book.GetEntry("xl/worksheets/s1.xml")!.Open();
            var doc = XDocument.Load(xml);
            XNamespace ns = doc.Root!.Name.Namespace;
            XElement Cell(string name) => doc.Descendants(ns + "c").Single(cell => (string?)cell.Attribute("r") == name);
            Assert.Equal("2", (string?)Cell("A2").Attribute("s"));
            Assert.Equal("4", (string?)Cell("B2").Attribute("s"));
            Assert.Equal("1.01234", Cell("B2").Value);
            Assert.Equal("000012", Cell("C2").Value);
            Assert.Equal("inlineStr", (string?)Cell("D2").Attribute("t"));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory,true); }
    }

    private sealed class Fixture : IOpeningStock
    {
        private string ProductId => Package.Key("product",First.Product);
        private readonly Dictionary<string,InventoryDocument> _docs = new();
        internal GetBalanceReply Balance { get; } = new();
        internal List<StockItem> Stock { get; } = [];
        internal List<(string Original,string Reversal)> Reversals { get; } = [];
        internal bool ConcurrentMovement { get; set; }
        internal Fixture()
        {
            foreach (var lot in Package.Lots)
            {
                var receipt = Package.Receipt(lot);
                _docs.Add(receipt,new InventoryDocument
                {
                    Id = receipt, Kind = InventoryDocumentKind.Receipt, Status = InventoryDocumentStatus.Posted
                });
                Balance.Lots.Add(new StockLot { ReceiptDocumentId = receipt, QuantityMilli = lot.QuantityMilli,
                    UnitCostKopecks = lot.UnitCostKopecks, ExpirationDate = lot.Expiry });
                Balance.QuantityMilli += lot.QuantityMilli;
            }
            Stock.Add(new StockItem { ProductId = ProductId, QuantityMilli = Balance.QuantityMilli });
        }

        public Task<ProductDetails?> ProductAsync(string product) => Task.FromResult<ProductDetails?>(new()
        {
            Id = ProductId, SourceId = First.Product, SourceSystem = Package.Source, Name = First.Name, PrimaryBarcode = First.Barcode,
            Profile = new ProductProfile { UnitId = Package.Key("unit","кг"), QuantityKind = ProductQuantityKind.Weighted }
        });

        public Task<InventoryDocument?> DocumentAsync(string id) => Task.FromResult(_docs.GetValueOrDefault(id));
        public Task<GetBalanceReply> BalanceAsync(string warehouse, string product) => Task.FromResult(Balance);
        public Task<SyncStockReply> SyncAsync(string warehouse, string epoch, long cursor)
        {
            var response = new SyncStockReply { CacheEpoch = "fixture", NextRevision = 1 };
            if (cursor == 0) response.Items.AddRange(Stock);
            else if (ConcurrentMovement) response.NextRevision = 2;
            return Task.FromResult(response);
        }
        public Task<DocumentReply> ReverseAsync(string original, string id)
        {
            Reversals.Add((original,id));
            var lot = Balance.Lots.Single(l => l.ReceiptDocumentId == original);
            Balance.QuantityMilli -= lot.QuantityMilli;
            Balance.Lots.Remove(lot);
            _docs[original].Status = InventoryDocumentStatus.Reversed;
            _docs[original].ReversedByDocumentId = id;
            return Task.FromResult(new DocumentReply { DocumentId = id });
        }
    }
}

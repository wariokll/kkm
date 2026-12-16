using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Retail.Inventory.V1;
using Xunit;

namespace Retail.BackOffice.Tests;

public sealed class OpeningTests
{
    private static readonly OpeningLot Lot = new("0001", "Мука", "02000001", "кг", "A", 1250, 1599, "", "обычный");
    private static readonly OpeningPackage Package = new(1, Guid.CreateVersion7(), "1c", Guid.CreateVersion7(), [Lot]);

    [Fact]
    public void KeysSurviveRoundTripAndDoNotDependOnMutableFields()
    {
        var copy = JsonSerializer.Deserialize<OpeningPackage>(
            JsonSerializer.Serialize(Package, OpeningPackage.Json), OpeningPackage.Json)!;
        Assert.Empty(copy.Errors());
        var id = copy.Receipt(copy.Lots.Single());
        Assert.Equal(7, Guid.Parse(id).Version);
        Assert.Equal(id, Package.Receipt(Lot with { QuantityMilli = 123, UnitCostKopecks = 0 }));
        Assert.NotEqual(id, Package.Receipt(Lot with { Lot = "B" }));
        Assert.NotEqual(id, (Package with { Warehouse = Guid.CreateVersion7() }).Receipt(Lot));
        Assert.NotEqual(id, Package.Receipt(Lot with { Product = "1" }));
        Assert.NotEqual(Package.Key("a", "b|c"), Package.Key("a|b", "c"));
    }

    [Fact]
    public void ControlAndIdentityAreExplicit()
    {
        foreach (var bad in new[]
        {
            Lot with { Control = "КМ" }, Lot with { Control = "ЕГАИС" }, Lot with { Unit = "шт" },
            Lot with { QuantityMilli = 0 }, Lot with { QuantityMilli = -500 }, Lot with { Expiry = "2026-02-29" },
            Lot with { UnitCostKopecks = -1 }, Lot with { Barcode = "100A0000" }, Lot with { Product = " 1" }
        }) Assert.NotEmpty((Package with { Lots = [bad] }).Errors());
        Assert.Empty((Package with { Lots = [Lot, Lot with { Lot = "B" }] }).Errors());
        Assert.NotEmpty((Package with { Lots = [Lot, Lot] }).Errors());
        Assert.NotEmpty((Package with { Lots = [Lot, Lot with { Product = "0002" }] }).Errors());
        Assert.NotEmpty((Package with { Lots = [Lot, Lot with { Lot = "B", Unit = "шт", QuantityMilli = 1000 }] }).Errors());
    }

    [Fact]
    public void CsvPreservesKeysAndQuotedFieldsAndRejectsRounding()
    {
        var path = Path.GetTempFileName();
        try
        {
            OpeningPackage Read(string amount)
            {
                File.WriteAllText(path, OpeningPackage.Header + "\n0001;\"Мука; вес\";02000001;кг;A;" + amount + ";15.99;;обычный");
                return OpeningPackage.FromCsv(path, Package.NamespaceId, Package.Source, Package.Warehouse);
            }
            Assert.Equal(Lot with { Name = "Мука; вес" }, Read("1,250").Lots.Single());
            Assert.Throws<InvalidDataException>(() => Read("1,2501"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void MatchingTotalIsNotEnoughToReconcile()
    {
        var actual = new GetBalanceReply { QuantityMilli = Lot.QuantityMilli, Lots = { new StockLot
        {
            QuantityMilli = Lot.QuantityMilli, UnitCostKopecks = Lot.UnitCostKopecks, ReceiptDocumentId = Package.Receipt(Lot)
        } } };
        Assert.Empty(OpeningImport.Reconcile(Package, [Lot], actual));
        actual.Lots[0].UnitCostKopecks++;
        Assert.Single(OpeningImport.Reconcile(Package, [Lot], actual));
        actual.Lots[0].ReceiptDocumentId = Guid.CreateVersion7().ToString();
        Assert.Equal(2, OpeningImport.Reconcile(Package, [Lot], actual).Count());
    }

    [Fact]
    public void ReturnRoundingAndBonusesSumToOriginalAmount()
    {
        var product = Guid.CreateVersion7();
        var sale = new SubmitRegisterSaleRequest
        {
            Lines = { new SaleLine { ProductId = product.ToString(), QuantityMilli = 3000 } },
            Pricing = new RegisterSalePricing { Lines = { new RegisterSaleLinePricing
                { ProductId = product.ToString(), TotalKopecks = 101, BonusPaymentKopecks = 11 } } }
        };
        var refund = new SubmitRegisterReturnRequest { Lines = { new SaleLine { ProductId = product.ToString(), QuantityMilli = 1000 } } };
        var total = Reports.NetLine(sale, null, product, 0);
        Assert.Equal(90m, total);
        Assert.Equal(total, Enumerable.Range(0, 3).Sum(i => Reports.NetLine(sale, refund, product, i*1000)));
        Assert.Null(Reports.NetLine(new(), null, product, 0));
    }

    [Fact]
    public void ExcelWritesStringsInsteadOfFormulasAndCsvEscapesText()
    {
        Assert.Equal("\"'  =1+1\"", Export.Csv("  =1+1"));
        Assert.Equal("-1,02", Export.Csv(-1.02m));
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var sheet = new Sheet("Данные", ["Строка", "Число"]);
            sheet.Add("=1+1", 1.02m);
            Export.Write(dir, [sheet]);
            Assert.Throws<IOException>(() => Export.Write(dir, [sheet]));
            using var book = ZipFile.OpenRead(Path.Combine(dir,"Отчёты.xlsx"));
            using var stream = book.GetEntry("xl/worksheets/s1.xml")!.Open();
            var doc = XDocument.Load(stream);
            XNamespace ns = doc.Root!.Name.Namespace;
            Assert.Empty(doc.Descendants(ns + "f"));
            Assert.Contains(doc.Descendants(ns + "t"), v => v.Value == "=1+1");
            Assert.Equal("1.02", doc.Descendants(ns + "v").Single().Value);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir,true); }
    }
}

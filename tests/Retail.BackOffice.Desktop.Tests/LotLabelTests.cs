using System.Xml.Linq;
using Retail.Inventory.V1;
using Xunit;

namespace Retail.BackOffice.Desktop.Tests;

public sealed class LotLabelTests
{
    private const string Code = "LOT1:048f234e5d6c7b8a90123456789abcde:42";

    [Fact]
    public void SvgContainsExactTextAndAnInternalQrWithoutExternalContent()
    {
        var label = Valid();
        var svg = label.Svg();
        var doc = XDocument.Parse(svg);
        XNamespace ns = "http://www.w3.org/2000/svg";
        Assert.Equal("svg",doc.Root!.Name.LocalName);
        Assert.Contains(doc.Descendants(ns + "text"),v => v.Value == Code);
        Assert.Contains(doc.Descendants(ns + "text"),v => v.Value.Contains("Чай <тест>"));
        Assert.Single(doc.Descendants(ns + "path"),p => (string?)p.Attribute("id") == "lot1-qr");
        Assert.DoesNotContain(doc.Descendants().Attributes(),a => a.Name.LocalName == "href");
        Assert.Empty(doc.Descendants(ns + "script"));
        Assert.Contains("Не КМ",svg);
    }

    [Fact]
    public void ScopeMismatchAndUnconfirmedOrDepletedCodesCannotBeRendered()
    {
        var candidate = Entry();
        var reply = new GetOrdinaryExpiryLotForLabelReply
            { WarehouseId = "wh", ProductId = "sku", OperationalDate = "2032-05-02", Lot = candidate };
        var resolution = new ResolveOrdinaryExpiryLotReply { OperationalDate = reply.OperationalDate, Lot = candidate.Clone() };
        Assert.Equal(Code,Create(reply,resolution).Code);
        reply.WarehouseId = "other";
        Assert.Throws<InvalidDataException>(() => Create(reply,resolution));
        reply.WarehouseId = "wh";
        reply.ProductId = "other";
        Assert.Throws<InvalidDataException>(() => Create(reply,resolution));
        reply.ProductId = "sku";
        resolution.Lot.LotCode = Code.Replace("048f","118f",StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => Create(reply,resolution));
        resolution.Lot = candidate.Clone();
        reply.Lot.FreeQuantityMilli = resolution.Lot.FreeQuantityMilli = 0;
        Assert.Throws<InvalidDataException>(() => Create(reply,resolution));
    }

    [Theory]
    [InlineData("1234567890123")]
    [InlineData("LOT1:048f234e5d6c7b8a90123456789abcde:043")]
    [InlineData("LOT1:048f234e5d6c7b8a90123456789abcde:41")]
    [InlineData("LOT1:048f234e5d6c7b8a90123456789abcde:42\n")]
    public void CodeMustBeCanonicalAndNameTheCurrentLot(string code) =>
        Assert.False(OrdinaryLotLabel.IsCodeFor(code,42));

    private static OrdinaryLotLabel Valid()
    {
        var offered = new GetOrdinaryExpiryLotForLabelReply
            { WarehouseId = "wh", ProductId = "sku", OperationalDate = "2032-05-02", Lot = Entry() };
        return Create(offered,new ResolveOrdinaryExpiryLotReply { OperationalDate = offered.OperationalDate, Lot = offered.Lot.Clone() });
    }

    private static OrdinaryLotLabel Create(GetOrdinaryExpiryLotForLabelReply reply,ResolveOrdinaryExpiryLotReply check) =>
        OrdinaryLotLabel.Create("wh","Склад & полка","sku","Чай <тест>",42,"2032-05-02",reply,check);

    private static OrdinaryExpiryLot Entry() => new()
    {
        LotId = 42, LotCode = Code, ExpirationDate = "2032-05-02", FreeQuantityMilli = 900,
        Status = StockLotExpiryStatus.DatedNotExpired
    };
}

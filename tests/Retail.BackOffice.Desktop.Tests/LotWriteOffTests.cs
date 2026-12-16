using Retail.Inventory.V1;
using Xunit;

namespace Retail.BackOffice.Desktop.Tests;

public sealed class LotWriteOffTests
{
    private static LotWriteOffTarget Target(int decimals) =>
        new(Guid.NewGuid().ToString(), "Склад", Guid.NewGuid().ToString(), "Товар", "2000000000015",
            41, 2225, "2027-01-15", "кг", decimals, Regulated: false);

    [Theory]
    [InlineData("1,001", 2)]
    [InlineData("1.5", 0)]
    [InlineData("0", 3)]
    [InlineData("-1", 3)]
    [InlineData("1e0", 3)]
    [InlineData("1.", 2)]
    [InlineData("2,226", 3)]
    public void RejectsWrongPrecisionOrOutOfRangeQuantity(string input, int decimals) =>
        Assert.Throws<FormatException>(() => Target(decimals).Prepare(input, "Утилизация"));

    [Fact]
    public void ReplayPreservesExactWarehouseSkuLotQuantityReasonAndUuid()
    {
        var target = Target(3);
        var prepared = target.Prepare("1,001", "  Утилизация  ");
        var changedCopy = prepared.ToProto();
        changedCopy.Lines[0].LotId = 0;
        changedCopy.WarehouseId = "other";
        var exact = prepared.ToProto();
        Assert.Equal(exact, prepared.ToProto());
        Assert.Equal(prepared.Id, exact.DocumentId);
        Assert.Equal(target.WarehouseId, exact.WarehouseId);
        Assert.Equal("Утилизация", exact.Reason);
        Assert.Equal(new StockMovementLine { ProductId = target.ProductId, LotId = 41, QuantityMilli = 1001 },
            Assert.Single(exact.Lines));
        Assert.Throws<FormatException>(() => (target with { Regulated = true }).Prepare("1", "Причина"));
        Assert.Throws<FormatException>(() => target.Prepare("1", " "));
    }
}

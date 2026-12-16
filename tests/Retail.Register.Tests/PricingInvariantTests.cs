using Retail.Inventory.V1;
using Retail.Pricing;
using Xunit;

namespace Retail.Register.Tests;

public sealed class PricingInvariantTests
{
    private static readonly BasketProduct Product = new("milk", "Молоко", "шт", 0);
    private static readonly BasketPrice Price = new("price", 101, true, "VAT", VatTreatment.Rate, 1000);

    [Theory]
    [InlineData(101, 500, true, 0, 0, 51, 0, 0)]
    [InlineData(101, 500, true, 0, 5000, 25, 0, 26)]
    [InlineData(12000, 1250, true, 2000, 1000, 13500, 2250, 1500)]
    [InlineData(10000, 1250, false, 2000, 1000, 13500, 2250, 1500)]
    [InlineData(10000, 1250, false, 2000, 10000, 0, 0, 15000)]
    public void WeightVatAndDiscountAreRoundedAtLineLevel(long price, long quantity, bool included,
        int rate, int discount, long gross, long vat, long savings)
    {
        var result = RegisterLinePricing.Calculate(price, quantity, included, rate, discount);
        Assert.Equal(((decimal)gross, (decimal)vat, (decimal)savings), result);
    }

    [Fact]
    public void AllPartialWeightRefundsReturnTheOriginalAmountToTheKopeck()
    {
        var weighted = Product with { QuantityDecimals = 3, Unit = "кг" };
        var original = new BasketLine(weighted, Price, 2517, 247, 22, 7, 17);
        long already = 0;
        var refunds = new List<BasketLine>();
        foreach (var portion in new long[] { 137, 333, 800, 9, 1238 })
        {
            var line = Assert.Single(CashReturnPricing.Quote([new(original, already)], [new(weighted.Id, portion)]));
            refunds.Add(line);
            already += portion;
        }
        Assert.Equal(original.QuantityMilli, refunds.Sum(line => line.QuantityMilli));
        Assert.Equal(original.TotalKopecks, refunds.Sum(line => line.TotalKopecks));
        Assert.Equal(original.VatKopecks, refunds.Sum(line => line.VatKopecks));
        Assert.Equal(original.DiscountKopecks, refunds.Sum(line => line.DiscountKopecks));
        Assert.Equal(original.BonusPaymentKopecks, refunds.Sum(line => line.BonusPaymentKopecks));
        var error = Assert.Throws<CashReturnException>(() =>
            CashReturnPricing.Quote([new(original, already)], [new(weighted.Id, 1)]));
        Assert.Equal(CashReturnError.ExceedsRemaining, error.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SerializedReturnsPreserveRemaindersAndDisallowRepeatingTheSameUnit(bool egais)
    {
        string[] units = ["C", "A", "B"];
        var original = new BasketLine(Product with { RequiresEgaisMark = egais, Alcohol = egais },
            Price, 3000, 299, 27, 4,
            EgaisMarks: egais ? units : null,
            MarkingCodes: egais ? null : units.Select(code => new BasketMarkingCode(code, 8, "fixture", 1)).ToArray());
        var available = units.ToList();
        var refunds = new List<BasketLine>();
        CashReturnItem Item() => new(original, (units.Length - available.Count) * 1000L,
            egais ? available : null, egais ? null : available);
        CashReturnQuantity Selection(string code) =>
            new(Product.Id, 1000, egais ? [code] : null, egais ? null : [code]);

        foreach (var unit in new[] { "B", "C", "A" })
        {
            var line = Assert.Single(CashReturnPricing.Quote([Item()], [Selection(unit)]));
            // The spare kopecks go to the first two units, by sorted mark for EGAIS
            // and by original scan order for marked goods, never by return order.
            Assert.Equal(unit == (egais ? "C" : "B") ? 99L : 100L, line.TotalKopecks);
            refunds.Add(line);
            available.Remove(unit);
            if (available.Count > 0)
            {
                var error = Assert.Throws<CashReturnException>(() =>
                    CashReturnPricing.Quote([Item()], [Selection(unit)]));
                Assert.Equal(egais ? CashReturnError.InvalidEgaisMarks : CashReturnError.InvalidMarkingCodes,
                    error.Error);
            }
        }
        Assert.Equal(original.TotalKopecks, refunds.Sum(line => line.TotalKopecks));
        Assert.Equal(original.DiscountKopecks, refunds.Sum(line => line.DiscountKopecks));
        Assert.Equal(original.VatKopecks, refunds.Sum(line => line.VatKopecks));
    }

    [Fact]
    public void AllocatingBonusAcrossLinesConservesMoneyAtLargeAndSmallTotals()
    {
        foreach (var total in new[] { 3L, 199, 10001, long.MaxValue })
        {
            var first = total / 3;
            var amounts = new[] { first, first, total - first - first };
            foreach (var paid in new[] { 0, 1, total / 2, total - 1, total })
            {
                long handled = 0, allocated = 0;
                foreach (var amount in amounts)
                {
                    var partial = RegisterLinePricing.AllocateBonus(paid, handled, amount, total);
                    Assert.InRange(partial, 0L, amount);
                    allocated = checked(allocated + partial);
                    handled += amount;
                }
                Assert.Equal(paid, allocated);
            }
        }
    }
}

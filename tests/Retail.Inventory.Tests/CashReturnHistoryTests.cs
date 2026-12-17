using Grpc.Core;
using Retail.Inventory.V1;
using Xunit;

namespace Retail.Inventory.Tests;

public sealed class CashReturnHistoryTests
{
    private static readonly Guid ProductA = new("00000000-0000-4000-8000-000000000001");
    private static readonly Guid ProductB = new("00000000-0000-4000-8000-000000000002");

    [Fact]
    public void MixedHistoryUsesTheCapturedSingleProductAndModernLineAmounts()
    {
        var history = new CashReturnHistory();
        history.AddLegacy(Legacy(ProductA, 10, 1, 3, 1));
        history.Add(ProductA, new(500, 10, 1, 2, 0));
        history.Add(ProductB, new(500, 14, 2, 4, 1));

        history.Verify(new Dictionary<Guid, CashReturnHistory.Amounts>
        {
            [ProductA] = new(1000, 20, 2, 5, 1),
            [ProductB] = new(500, 14, 2, 4, 1)
        });
    }

    [Theory]
    [InlineData(1, 0, 0, 0)]
    [InlineData(0, 1, 0, 0)]
    [InlineData(0, 0, 1, 0)]
    [InlineData(0, 0, 0, 1)]
    public void OppositeLegacyAndModernKopecksCannotCancelAcrossProducts(int total, int vat, int discount, int bonus)
    {
        var history = new CashReturnHistory();
        history.AddLegacy(Legacy(ProductA, 10 + total, 1 + vat, 3 + discount, 1 + bonus));
        history.Add(ProductB, new(500, 14 - total, 2 - vat, 4 - discount, 1 - bonus));
        var error = Assert.Throws<RpcException>(() => history.Verify(new Dictionary<Guid, CashReturnHistory.Amounts>
        {
            [ProductA] = new(500, 10, 1, 3, 1),
            [ProductB] = new(500, 14, 2, 4, 1)
        }));
        Assert.Equal(StatusCode.FailedPrecondition, error.StatusCode);
        Assert.Contains("Reconcile manually", error.Status.Detail);
    }

    [Fact]
    public void TwoLegacyReceiptsCannotShiftAKopeckWhenAThirdModernPortionIsPresent()
    {
        var history = new CashReturnHistory();
        history.AddLegacy(Legacy(ProductA, 11, 1, 3, 1));
        history.AddLegacy(Legacy(ProductB, 13, 2, 4, 1));
        history.Add(ProductA, new(500, 10, 1, 2, 0));

        Assert.Equal(StatusCode.FailedPrecondition, Assert.Throws<RpcException>(() =>
            history.Verify(new Dictionary<Guid, CashReturnHistory.Amounts>
            {
                [ProductA] = new(1000, 20, 2, 5, 1),
                [ProductB] = new(500, 14, 2, 4, 1)
            })).StatusCode);
    }

    [Fact]
    public void LegacyMultiProductReceiptRequiresManualReconciliationEvenWithCorrectReceiptTotals()
    {
        var history = new CashReturnHistory();
        var legacy = Legacy(ProductA, 24, 3, 7, 2);
        legacy.Lines.Add(new SaleLine { ProductId = ProductB.ToString(), QuantityMilli = 500 });

        var error = Assert.Throws<RpcException>(() => history.AddLegacy(legacy));
        Assert.Equal(StatusCode.FailedPrecondition, error.StatusCode);
        Assert.Contains("no verified amounts by product", error.Status.Detail);
        Assert.Contains("Reconcile manually", error.Status.Detail);
    }

    private static SubmitRegisterReturnRequest Legacy(Guid product, long total, long vat, long discount, long bonus) => new()
    {
        Lines = { new SaleLine { ProductId = product.ToString(), QuantityMilli = 500 } },
        TotalKopecks = total, VatKopecks = vat, DiscountKopecks = discount, BonusPaymentKopecks = bonus
    };
}

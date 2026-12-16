namespace Retail.Pricing;

internal static class RegisterLinePricing
{
    public static (decimal Total, decimal Vat, decimal Discount) Calculate(long unitAmountKopecks,
        long quantityMilli, bool includesVat, int vatRateBasisPoints, int discountBasisPoints)
    {
        var amount = unitAmountKopecks * (quantityMilli / 1000m);
        var rate = vatRateBasisPoints / 10_000m;
        var factor = 1 - discountBasisPoints / 10_000m;
        var gross = includesVat ? amount : amount * (1 + rate);
        var discountedGross = gross * factor;
        var total = Round(discountedGross);
        var vat = includesVat ? discountedGross * rate / (1 + rate) : amount * rate * factor;
        return (total, Round(vat), Round(gross) - total);
    }

    private static decimal Round(decimal amount) => decimal.Round(amount, 0, MidpointRounding.AwayFromZero);

    public static long BonusFor(long totalKopecks, int rateBasisPoints) =>
        (long)((Int128)totalKopecks * rateBasisPoints / 10_000);

    public static long Portion(long total, long part, long whole) =>
        whole == 0 ? 0 : (long)(((Int128)total * part + whole / 2) / whole);

    public static long AllocateBonus(long paid, long previous, long line, long total) =>
        Portion(paid, previous + line, total) - Portion(paid, previous, total);

    public static long EgaisBottlePrice(long total, int units, int index) =>
        PackageShare(total, units, index);

    public static long PackageShare(long amount, int units, int index) =>
        amount / units + (index < amount % units ? 1 : 0);

    public static (long Total, long Vat, long Discount) MarkedReturnedAmounts(long total, long vat, long discount,
        IReadOnlyList<string> original, IReadOnlySet<string> returned)
    {
        long returnedTotal = 0;
        long returnedVat = 0;
        long returnedDiscount = 0;
        for (var index = 0; index < original.Count; index++)
        {
            if (returned.Contains(original[index]))
            {
                returnedTotal += PackageShare(total, original.Count, index);
                returnedVat += PackageShare(vat, original.Count, index);
                returnedDiscount += PackageShare(discount, original.Count, index);
            }
        }
        return (returnedTotal, returnedVat, returnedDiscount);
    }

    public static (long Total, long Vat, long Discount) EgaisReturnedAmounts(long total, long vat, long discount,
        IEnumerable<string> original, IReadOnlySet<string> returned)
    {
        var marks = original.OrderBy(mark => mark, StringComparer.Ordinal).ToArray();
        long running = 0;
        long returnedTotal = 0;
        long returnedVat = 0;
        long returnedDiscount = 0;
        for (var index = 0; index < marks.Length; index++)
        {
            var price = EgaisBottlePrice(total, marks.Length, index);
            if (returned.Contains(marks[index]))
            {
                returnedTotal += price;
                returnedVat += Portion(vat, running + price, total) - Portion(vat, running, total);
                returnedDiscount += Portion(discount, index + 1, marks.Length) - Portion(discount, index, marks.Length);
            }
            running += price;
        }
        return (returnedTotal, returnedVat, returnedDiscount);
    }
}

using Xunit;

namespace Retail.BackOffice.Tests;

public sealed class PilotActualTests
{
    private static readonly Guid Store = Guid.NewGuid(), Warehouse = Guid.NewGuid(), Product = Guid.NewGuid();
    private static PilotMapping Sample() => new(1, [new(Warehouse, Store, "01", "W01")], [new(Product, "00017")],
        [new(101, Warehouse, Product, "L01"), new(102, Warehouse, Product, "L02"), new(103, Warehouse, Product, "L03")]);

    [Fact]
    public void TradingDateUsesTheChosenZoneRatherThanMachineOrUtcDate()
    {
        var captured = new DateTime(2026, 12, 16, 22, 30, 0, DateTimeKind.Utc);
        PilotActual.RequireToday(new DateOnly(2026, 12, 17), captured, TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow"));
        PilotActual.RequireToday(new DateOnly(2026, 12, 16), captured, TimeZoneInfo.Utc);
        Assert.Throws<InvalidDataException>(() =>
            PilotActual.RequireToday(new DateOnly(2026, 12, 16), captured, TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow")));
    }

    [Fact]
    public void ConfirmedZeroIsDifferentFromMissingAndFromNegative()
    {
        var mapping = Sample();
        PilotActual.Validate(mapping);
        var (observed, missing) = PilotActual.Match(mapping,
            [new(103, Warehouse, Product, 1, -125), new(101, Warehouse, Product, 2, 0)]);
        Assert.Equal(new long[] { 0, -125 }, observed.Select(x => x.Quantity));
        Assert.Equal("00017", observed[0].Key.Product);
        Assert.Equal("L02", Assert.Single(missing).Key.Lot);
        Assert.Equal("not_found", missing[0].Reason);
        var noMovements = PilotActual.Match(mapping, [new(102, Warehouse, Product, 0, 0)]);
        Assert.Empty(noMovements.Observed);
        Assert.Contains(noMovements.Missing, x => x.Key.Lot == "L02" && x.Reason == "no_movements");
    }

    [Fact]
    public void RefusesAmbiguousUnsafeAndUnapprovedKeys()
    {
        var mapping = Sample();
        Assert.Throws<InvalidDataException>(() => PilotActual.Validate(mapping with
            { Lots = [mapping.Lots[0], mapping.Lots[1] with { Lot = mapping.Lots[0].Lot }] }));
        Assert.Throws<InvalidDataException>(() => PilotActual.Validate(mapping with
            { Products = [new(Product, "=1+1")] }));
        Assert.Throws<InvalidDataException>(() => PilotActual.Validate(mapping with
            { Lots = [new(101, Guid.NewGuid(), Product, "L01")] }));
        Assert.Throws<InvalidDataException>(() => PilotActual.Match(mapping,
            [new(999, Warehouse, Product, 1, 1000)]));
        Assert.Throws<InvalidDataException>(() => PilotActual.Match(mapping,
            [new(101, Warehouse, Guid.NewGuid(), 1, 1000)]));
    }
}

using Microsoft.Extensions.Configuration;

namespace Retail.Inventory;

// Kept separate from the remote Piot clock and its product-group checks.
internal sealed class MarkedSaleExpiry
{
    private readonly Dictionary<Guid, TimeZoneInfo> _warehouses = [];
    private readonly TimeProvider _clock;

    public MarkedSaleExpiry(IConfiguration configuration, TimeProvider clock)
    {
        _clock = clock;
        var section = configuration.GetSection("RetailMarkedSaleExpiry:WarehouseTimeZones");
        if (section.Value is not null)
        {
            throw new InvalidOperationException("RetailMarkedSaleExpiry:WarehouseTimeZones must map warehouse UUIDs to IANA time zones.");
        }

        foreach (var item in section.GetChildren())
        {
            if (!Guid.TryParseExact(item.Key, "D", out var warehouse) || warehouse == Guid.Empty
                || item.GetChildren().Any()
                || item.Value is not { } zone || !zone.Contains('/') || zone.Trim() != zone
                || !TimeZoneInfo.TryConvertIanaIdToWindowsId(zone, out _)
                || !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var timeZone)
                || !_warehouses.TryAdd(warehouse, timeZone))
            {
                throw new InvalidOperationException("RetailMarkedSaleExpiry:WarehouseTimeZones requires a unique warehouse UUID and an explicit IANA Area/Location time zone.");
            }
        }
    }

    public TimeZoneInfo? Zone(Guid warehouse) => _warehouses.GetValueOrDefault(warehouse);

    public DateOnly LocalDate(TimeZoneInfo timeZone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), timeZone).DateTime);
}

using System.Globalization;
using Retail.Inventory.V1;

namespace Retail.Register.Desktop;

internal sealed record RegisterLotContext(Guid ReceiptId, string WarehouseId, string ProductId, long QuantityMilli,
    DateOnly Date, LotExpiryInteractionMode Mode);

internal sealed record RegisterLotSelection(RegisterLotContext Context, long LotId, string Code,
    RegisterLotPricePreview? PricePreview = null);

internal sealed record RegisterLotPricePreview(long StandardUnitKopecks, long? MarkdownUnitKopecks)
{
    internal string Describe() => MarkdownUnitKopecks is { } marked
        ? $"Уценка {Format(marked)} · обычная {Format(StandardUnitKopecks)} за ед."
        : $"Обычная цена {Format(StandardUnitKopecks)} за ед.";

    private static string Format(long kopecks) =>
        (kopecks / 100m).ToString("0.00", CultureInfo.GetCultureInfo("ru-RU")) + " ₽";
}

internal static class RegisterLotPreview
{
    // Temporary, explicit test-only per-warehouse policy. A real POS endpoint/driver never reads this opt-in.
    internal static LotExpiryInteractionMode LabMode(string origin, bool hardware, string warehouse, string? mappings)
    {
        if (hardware || !Uri.TryCreate(origin, UriKind.Absolute, out var address) || !address.IsLoopback
            || !Guid.TryParseExact(warehouse, "D", out var id)) return LotExpiryInteractionMode.SummaryOnly;
        LotExpiryInteractionMode? result = null;
        foreach (var item in (mappings ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = item.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "D", out var key) || key != id) continue;
            if (result.HasValue) return LotExpiryInteractionMode.SummaryOnly;
            result = parts[1] switch
            {
                "scan" => LotExpiryInteractionMode.InternalLotCode,
                "manual" => LotExpiryInteractionMode.ManualSelection,
                _ => LotExpiryInteractionMode.SummaryOnly
            };
        }
        return result ?? LotExpiryInteractionMode.SummaryOnly;
    }

    internal static bool TryCode(string code, out long lot)
    {
        lot = 0;
        if (!code.StartsWith("LOT1:", StringComparison.Ordinal) || code.Length is < 39 or > 57 || code[37] != ':') return false;
        if (!code.AsSpan(5, 32).ToString().All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')) return false;
        var number = code.AsSpan(38);
        return number[0] != '0' && long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out lot) && lot > 0;
    }
}

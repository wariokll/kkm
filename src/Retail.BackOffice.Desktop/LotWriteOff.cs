using System.Globalization;
using Retail.Inventory.V1;

namespace Retail.BackOffice.Desktop;

internal sealed record LotWriteOffTarget(string WarehouseId, string Warehouse, string ProductId, string Product, string Barcode,
    long LotId, long BookQuantityMilli, string Expiration, string Unit, int QuantityDecimals, bool Regulated)
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    internal static LotWriteOffTarget From(string warehouseId, string warehouse, ProductDetails product, StockLot lot) =>
        new(warehouseId, warehouse, product.Id, product.Name, product.PrimaryBarcode, lot.LotId, lot.QuantityMilli, lot.ExpirationDate,
            product.Unit?.Symbol ?? "", product.Unit?.QuantityDecimals ?? 3,
            product.EgaisAlcohol || product.RequiresEgaisMark || product.Profile?.Alcohol is not null
            || product.MarkingGroupId > 0 || product.Profile?.RequiresMarking == true
            || lot.EgaisRegistrationId.Length != 0 || lot.EgaisForm2Id.Length != 0);

    internal string Quantity(long value) => (value / 1000m).ToString("0.###", Russian) + (Unit == "" ? "" : " " + Unit);
    internal string ExpiryLabel => DateOnly.TryParseExact(Expiration, "yyyy-MM-dd", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var end) ? end.ToString("dd.MM.yyyy", Russian) : "не указан";

    internal LotWriteOffRequest Prepare(string quantityText, string reasonText)
    {
        if (Regulated) throw new FormatException("Нужна специализированная операция для маркировки или ЕГАИС.");
        if (LotId <= 0 || QuantityDecimals is < 0 or > 3)
            throw new FormatException("Не удалось определить партию или точность единицы. Обновите список партий.");
        var reason = reasonText.Trim();
        if (reason.Length is 0 or > 200)
            throw new FormatException("Укажите причину (до 200 символов).");
        var input = quantityText.Trim().Replace(',', '.');
        var dot = input.IndexOf('.');
        if (input.Any(ch => !char.IsAsciiDigit(ch) && ch != '.')
            || (dot >= 0 && (input.Length - dot - 1 == 0 || input.Length - dot - 1 > QuantityDecimals))
            || !decimal.TryParse(input, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var quantity)
            || quantity <= 0 || quantity > 1_000_000_000m)
        {
            throw new FormatException(QuantityDecimals == 0 ? "Введите целое положительное количество."
                : $"Введите положительное количество: до {QuantityDecimals} знаков после запятой.");
        }
        var milli = decimal.ToInt64(quantity * 1000m);
        if (milli > BookQuantityMilli)
            throw new FormatException("Количество больше учётного остатка выбранной партии. Обновите список партий.");
        return new(this, Guid.CreateVersion7().ToString(), milli, reason);
    }
}

// Only scalars are retained. The screen never mutates the selected lot, reason, quantity or UUID of a confirmed request.
internal sealed record LotWriteOffRequest(LotWriteOffTarget Target, string Id, long QuantityMilli, string Reason)
{
    internal PostWriteOffRequest ToProto() => new()
    {
        DocumentId = Id, WarehouseId = Target.WarehouseId, Reason = Reason,
        Lines = { new StockMovementLine { ProductId = Target.ProductId, LotId = Target.LotId, QuantityMilli = QuantityMilli } }
    };
}

internal sealed record LotWriteOffResult(LotWriteOffRequest? Pending, DocumentReply? Confirmed, bool Conflict = false, bool Reversed = false);

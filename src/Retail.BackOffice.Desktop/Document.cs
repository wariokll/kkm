using System.Globalization;
using Retail.Inventory.V1;
using Retail.Pricing;

namespace Retail.BackOffice.Desktop;

internal enum Operation { Receipt, Count, WriteOff, Revalue }

internal sealed record Scan(string Barcode, long Quantity, long? Cost, string Expiry)
{
    internal static Scan[] Read(string text, Operation op)
    {
        var rows = new List<Scan>();
        using var reader = new StringReader(text);
        int n = 0;
        while (reader.ReadLine() is { } line)
        {
            n++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            var cells = line.Split([';', '\t'], StringSplitOptions.TrimEntries);
            var code = cells[0];
            if (code.Length is not (8 or 12 or 13 or 14) || !code.All(char.IsAsciiDigit))
                throw new FormatException($"Строка {n}: нужен штрихкод из 8, 12, 13 или 14 цифр.");
            if (cells.Length is < 2 or > 4 || (op is Operation.Revalue or Operation.WriteOff && cells.Length != 2))
                throw new FormatException($"Строка {n}: проверьте число колонок.");
            long Number(string str, int factor)
            {
                if (!decimal.TryParse(str.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
                    || value > 1_000_000_000_000m / factor || value * factor != decimal.Truncate(value * factor))
                    throw new FormatException($"Строка {n}: проверьте число «{str}». Допустимо до {(factor == 100 ? 2 : 3)} знаков после запятой.");
                return (long)(value * factor);
            }
            var qty = op == Operation.Revalue ? 0 : Number(cells[1], 1000);
            if (qty == 0 && op is Operation.Receipt or Operation.WriteOff)
                throw new FormatException($"Строка {n}: количество должно быть больше нуля.");
            long? cost = op == Operation.Revalue ? Number(cells[1], 100)
                : cells.Length > 2 && cells[2] != "" ? Number(cells[2], 100) : null;
            if (cost is null && op == Operation.Receipt)
                throw new FormatException($"Строка {n}: нет себестоимости единицы.");
            var date = cells.Length == 4 ? cells[3] : "";
            if (date != "" && !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                throw new FormatException($"Строка {n}: срок годности должен быть в формате ГГГГ-ММ-ДД.");
            rows.Add(new Scan(code, qty, cost, date));
            if (rows.Count > 100) throw new FormatException("В документе допускается до 100 строк.");
        }
        if (rows.Count == 0) throw new FormatException("Добавьте хотя бы одну строку.");
        return rows.ToArray();
    }
}

internal sealed record DraftInput(Operation Kind, string Warehouse, string Supplier, string PriceType, string Reason, string Rows);

// Keep the preview's exact versions and UUID on retries, even when the previous RPC timed out.
internal sealed class Draft(DraftInput input)
{
    internal DraftInput Input => input;
    internal string Id { get; } = Guid.CreateVersion7().ToString();
    internal List<string> Preview { get; } = [];
    internal PostInventoryCountRequest Count { get; } = new() { WarehouseId = input.Warehouse };
    internal PostReceiptRequest Receipt { get; } = new() { WarehouseId = input.Warehouse, SupplierId = input.Supplier };
    internal PostWriteOffRequest WriteOff { get; } = new() { WarehouseId = input.Warehouse, Reason = input.Reason };
    internal PostRevaluationRequest Revalue { get; } = new()
    {
        PriceTypeId = input.PriceType, EffectiveFrom = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
    };
    internal bool RequiresDiscountPreservation { get; private set; }
    private readonly HashSet<string> products = [];

    internal void Add(Scan row, ProductDetails product, InventorySnapshot? snapshot = null, GetProductPriceReply? quote = null)
    {
        if (!products.Add(product.Id))
            throw new FormatException($"Товар «{product.Name}» повторяется. Проверьте количества и штрихкоды.");
        if (input.Kind != Operation.Revalue && (product.EgaisAlcohol || product.RequiresEgaisMark ||
            product.MarkingGroupId > 0 || product.Profile?.RequiresMarking == true || product.Profile?.Alcohol is not null))
            throw new FormatException($"«{product.Name}»: используйте специализированную операцию для алкоголя и маркировки.");
        var title = $"{product.Name}   ·   {row.Barcode}";
        switch (input.Kind)
        {
            case Operation.Count:
                if (snapshot?.Balance is null || string.IsNullOrEmpty(snapshot.CacheEpoch))
                    throw new FormatException("Нет снимка остатков.");
                if (Count.CacheEpoch != "" && Count.CacheEpoch != snapshot.CacheEpoch)
                    throw new FormatException("База изменилась. Обновите снимок.");
                Count.CacheEpoch = snapshot.CacheEpoch;
                Count.DocumentId = Id;
                var delta = row.Quantity - snapshot.Balance.QuantityMilli;
                var line = new InventoryCountLine
                {
                    ProductId = product.Id, ExpectedRevision = snapshot.Revision, CountedQuantityMilli = row.Quantity
                };
                if (delta > 0)
                {
                    line.SurplusUnitCostKopecks = row.Cost ?? throw new FormatException($"{title}: укажите себестоимость излишка.");
                    line.SurplusExpirationDate = row.Expiry;
                }
                Count.Lines.Add(line);
                Preview.Add($"{title}   ·   учёт {snapshot.Balance.QuantityMilli / 1000m:0.###} → факт {row.Quantity / 1000m:0.###}" +
                    $"   ·   разница {delta / 1000m:+0.###;-0.###;0}" +
                    (delta > 0 ? $"   ·   {row.Cost / 100m:N2} ₽ {row.Expiry}" : ""));
                break;
            case Operation.Receipt:
                Receipt.DocumentId = Id;
                Receipt.Lines.Add(new ReceiptLine
                {
                    ProductId = product.Id, QuantityMilli = row.Quantity, UnitCostKopecks = row.Cost!.Value, ExpirationDate = row.Expiry
                });
                Preview.Add($"{title}   ·   {row.Quantity / 1000m:0.###} × {row.Cost / 100m:N2} ₽   {row.Expiry}");
                break;
            case Operation.WriteOff:
                WriteOff.DocumentId = Id;
                WriteOff.Lines.Add(new StockMovementLine { ProductId = product.Id, QuantityMilli = row.Quantity });
                Preview.Add($"{title}   ·   списать {row.Quantity / 1000m:0.###} по FIFO");
                break;
            case Operation.Revalue:
                if (quote?.Price is not { Id.Length: > 0 } price || quote.VatRate is not { } vat)
                    throw new FormatException("Нет действующей цены или ставки НДС для расчёта.");
                if (price.DiscountBasisPoints != 0 && !quote.SupportsDiscountPreservingRevaluation)
                    throw new FormatException("Сервер не подтвердил сохранение скидки. Обновите сервер перед переоценкой.");
                RequiresDiscountPreservation |= price.DiscountBasisPoints != 0;
                decimal PerUnit(long amount) => RegisterLinePricing.Calculate(amount, 1000, price.IncludesVat,
                    vat.RateBasisPoints, price.DiscountBasisPoints).Total / 100m;
                Revalue.DocumentId = Id;
                Revalue.Lines.Add(new RevaluationLine
                {
                    ProductId = product.Id, ExpectedPriceId = price.Id, AmountKopecks = row.Cost!.Value
                });
                Preview.Add($"{title}   ·   базовая цена {price.AmountKopecks / 100m:N2} → {row.Cost / 100m:N2} ₽" +
                    $"   ·   скидка {price.DiscountBasisPoints / 100m:0.##}% сохраняется" +
                    $"   ·   к оплате за единицу {PerUnit(price.AmountKopecks):N2} → {PerUnit(row.Cost.Value):N2} ₽ с {Revalue.EffectiveFrom}");
                break;
        }
    }
}

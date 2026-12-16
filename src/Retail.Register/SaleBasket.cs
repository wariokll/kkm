using System.Text.Json.Serialization;
using Retail.Inventory.V1;
using Retail.Marking;
using Retail.Pricing;

namespace Retail.Register;

public sealed record BasketProduct(string Id, string Name, string Unit, int QuantityDecimals,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RequiresEgaisMark = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Alcohol = false);

public sealed record BasketPrice(string Id, long AmountKopecks, bool IncludesVat, string VatCode,
    VatTreatment VatTreatment, int VatRateBasisPoints,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int DiscountBasisPoints = 0);

public sealed record BasketMarkingCode(string Code, int ProductGroup, string RequestId, long CheckedAtUnixMilliseconds);

public sealed record BasketLine(BasketProduct Product, BasketPrice Price, long QuantityMilli, long TotalKopecks, long VatKopecks,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long DiscountKopecks = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long BonusPaymentKopecks = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? EgaisMarks = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<BasketMarkingCode>? MarkingCodes = null);

public enum BasketError
{
    ProductNotFound,
    PriceUnavailable,
    InvalidQuantity,
    TooManyProducts,
    AmountTooLarge,
    CatalogChanged,
    InvalidHeldBasket,
    HeldBasketChanged,
    BonusCardUnavailable,
    EgaisMarkInvalid,
    EgaisMarkDuplicate,
    TooManyEgaisMarks,
    EgaisQuantityBelowScanned,
    MarkingVerificationRequired,
    MarkingCodeInvalid,
    MarkingCodeDuplicate,
    TooManyMarkingCodes,
    MarkingQuantityFromScans,
    MarkingGtinAmbiguous,
    MarkingProductUnsupported
}

public sealed class BasketException(BasketError error) : Exception(error.ToString())
{
    public BasketError Error { get; } = error;
}

public sealed partial class SaleBasket
{
    private const int MaxProducts = 100;
    private const long MaxQuantityMilli = 1_000_000_000_000;
    private readonly StockCache _cache;
    private readonly string _server;
    private readonly string _priceTypeId;
    private readonly DateOnly _date;
    private readonly string? _warehouseId;
    private readonly List<BasketLine> _lines = [];

    public SaleBasket(StockCache cache, string server, string priceTypeId, DateOnly date, string? warehouseId = null)
    {
        _cache = cache;
        _server = server;
        _priceTypeId = priceTypeId;
        _date = date;
        _warehouseId = warehouseId;
        Lines = _lines.AsReadOnly();
    }

    public IReadOnlyList<BasketLine> Lines { get; }
    public Guid ReceiptId { get; private set; } = Guid.CreateVersion7();
    public string Origin => _server;
    public string PriceTypeId => _priceTypeId;
    public string? WarehouseId => Held?.WarehouseId ?? _warehouseId;
    internal HeldBasketContext? Held { get; set; }
    public BasketBonusCard? BonusCard { get; private set; }
    public string CatalogEpoch { get; private set; } = "";
    internal SemaphoreSlim MarkingScanGate { get; } = new(1, 1);
    public bool HasMarkingCodes => _lines.Any(line => line.MarkingCodes is { Count: > 0 });
    public long TotalKopecks => _lines.Sum(line => line.TotalKopecks);
    public long MaximumBonusPaymentKopecks => _lines.Any(line => line.Product.RequiresEgaisMark)
        ? _lines.Where(line => !line.Product.Alcohol && !line.Product.RequiresEgaisMark).Sum(line => line.TotalKopecks) : TotalKopecks;
    public long VatKopecks => _lines.Sum(line => line.VatKopecks);
    public long DiscountKopecks => _lines.Sum(line => line.DiscountKopecks);
    public long EstimatedBonusKopecks => EstimateBonus(0);

    public long EstimateBonus(long bonusPaymentKopecks) =>
        RegisterLinePricing.BonusFor(TotalKopecks - bonusPaymentKopecks, BonusCard?.AccrualBasisPoints ?? 0);

    internal static SaleBasket Restore(StockCache cache, string server, HeldBasketSummary summary, string epoch,
        DateOnly date, BasketLine[] lines, string cashierId, BasketBonusCard? bonusCard)
    {
        var basket = new SaleBasket(cache, server, summary.PriceTypeId, date, summary.WarehouseId)
        {
            ReceiptId = summary.Id,
            CatalogEpoch = epoch,
            Held = new HeldBasketContext(cashierId, summary.WarehouseId, summary.Revision),
            BonusCard = bonusCard
        };
        basket._lines.AddRange(lines);
        return basket;
    }

    public BasketLine AddBarcode(string barcode, long quantityMilli) => Add(barcode.Trim(), byBarcode: true, quantityMilli);

    public BasketLine AddProduct(string productId, long quantityMilli) => Add(productId, byBarcode: false, quantityMilli);

    internal BasketLine AddEgaisMark(string productId, string code)
    {
        var mark = code.Trim();
        if (mark.Length is 0 or > 256 || mark.Any(char.IsControl))
        {
            throw new BasketException(BasketError.EgaisMarkInvalid);
        }
        if (_lines.Any(line => line.EgaisMarks?.Contains(mark, StringComparer.Ordinal) == true))
        {
            throw new BasketException(BasketError.EgaisMarkDuplicate);
        }
        if (_lines.Sum(line => line.EgaisMarks?.Count ?? 0) >= 100)
        {
            throw new BasketException(BasketError.TooManyEgaisMarks);
        }
        return Add(productId, byBarcode: false, 1000, mark);
    }

    internal (string Epoch, ProductDetails Product) ResolveMarkingScan(string gtin, string scan)
    {
        var identity = MarkingDataMatrix.Identity(scan);
        var existing = _lines.SelectMany(line => line.MarkingCodes ?? []).ToArray();
        if (existing.Any(mark => MarkingDataMatrix.Identity(mark.Code) == identity))
        {
            throw new BasketException(BasketError.MarkingCodeDuplicate);
        }
        if (existing.Length >= 100)
        {
            throw new BasketException(BasketError.TooManyMarkingCodes);
        }

        var (epoch, product) = _cache.FindMarkingProduct(_server, gtin);
        if (product is null)
        {
            throw new BasketException(BasketError.ProductNotFound);
        }
        if (product.MarkingGroupId <= 0 || product.RequiresEgaisMark || product.Profile?.QuantityKind != ProductQuantityKind.Piece)
        {
            throw new BasketException(BasketError.MarkingProductUnsupported);
        }

        return (epoch, product);
    }

    internal BasketLine AddMarkingCode(string productId, string epoch, BasketMarkingCode scan) =>
        Add(productId, byBarcode: false, 1000, markingCode: scan, expectedEpoch: epoch);

    public void SetBonusCard(BonusCard? card)
    {
        BasketBonusCard? selection = null;
        if (card is not null)
        {
            if (_lines.Count == 0 || card.CacheEpoch != CatalogEpoch || !Guid.TryParseExact(card.Id, "D", out _)
                || !Guid.TryParseExact(card.CustomerId, "D", out _) || card.Program is not { AccrualBasisPoints: >= 0 and <= 10000 }
                || !Guid.TryParseExact(card.Program.Id, "D", out _))
            {
                throw new BasketException(BasketError.BonusCardUnavailable);
            }

            selection = new BasketBonusCard(card.Id, card.CustomerId, card.CustomerName, card.Program.Id, card.Program.AccrualBasisPoints);
        }

        if (selection != BonusCard)
        {
            SaveHeldSnapshot(_lines, selection);
            ResetAgeCheck();
            BonusCard = selection;
        }
    }

    public BasketLine SetQuantity(string productId, long quantityMilli)
    {
        var index = _lines.FindIndex(line => line.Product.Id == productId);
        if (index < 0)
        {
            throw new BasketException(BasketError.ProductNotFound);
        }

        return Replace(index, _lines[index].Product, _lines[index].Price, quantityMilli, CatalogEpoch);
    }

    public void Remove(string productId)
    {
        var index = _lines.FindIndex(line => line.Product.Id == productId);
        if (index >= 0)
        {
            if (_lines.Count == 1)
            {
                Clear();
                return;
            }

            var lines = new List<BasketLine>(_lines);
            lines.RemoveAt(index);
            ApplyLines(lines, CatalogEpoch);
        }
    }

    public void Clear()
    {
        if (Held is { } held)
        {
            _cache.CancelHeldBasket(Origin, held.CashierId, ReceiptId, held.Revision);
            Held = null;
        }
        ResetAgeCheck();
        _lines.Clear();
        BonusCard = null;
        ReceiptId = Guid.CreateVersion7();
        CatalogEpoch = "";
    }

    private BasketLine Add(string key, bool byBarcode, long quantityMilli, string? mark = null,
        BasketMarkingCode? markingCode = null, string? expectedEpoch = null)
    {
        var (epoch, product, quote) = _cache.ReadSaleQuote(_server, key, byBarcode, _priceTypeId, _date);
        if ((_lines.Count != 0 && epoch != CatalogEpoch) || (expectedEpoch is not null && epoch != expectedEpoch))
        {
            throw new BasketException(BasketError.CatalogChanged);
        }
        if (product is null)
        {
            throw new BasketException(BasketError.ProductNotFound);
        }
        if (markingCode is null && product.MarkingGroupId > 0)
        {
            throw new BasketException(BasketError.MarkingVerificationRequired);
        }
        if (markingCode is not null && (markingCode.ProductGroup != product.MarkingGroupId || product.RequiresEgaisMark
            || product.Profile?.QuantityKind != ProductQuantityKind.Piece))
        {
            throw new BasketException(BasketError.CatalogChanged);
        }
        if (mark is not null && !product.RequiresEgaisMark)
        {
            throw new BasketException(BasketError.EgaisMarkInvalid);
        }

        var index = _lines.FindIndex(line => line.Product.Id == product.Id);
        if (quantityMilli is <= 0 or > MaxQuantityMilli)
        {
            throw new BasketException(BasketError.InvalidQuantity);
        }

        if (index >= 0)
        {
            var previous = _lines[index];
            if (markingCode is not null && (previous.MarkingCodes is not { Count: > 0 } marks
                || marks.Any(code => code.ProductGroup != markingCode.ProductGroup)))
            {
                throw new BasketException(BasketError.MarkingQuantityFromScans);
            }
            var quantity = mark is null ? previous.QuantityMilli + quantityMilli
                : Math.Max(previous.QuantityMilli, ((previous.EgaisMarks?.Count ?? 0) + 1) * 1000L);
            return Replace(index, previous.Product with { RequiresEgaisMark = product.RequiresEgaisMark, Alcohol = IsAlcohol(product) },
                previous.Price, quantity, epoch, mark, markingCode);
        }

        if (quote?.Price is null || quote.VatRate is null)
        {
            throw new BasketException(BasketError.PriceUnavailable);
        }

        if (_lines.Count == MaxProducts)
        {
            throw new BasketException(BasketError.TooManyProducts);
        }

        return Replace(-1, new BasketProduct(product.Id, product.Name, product.Unit?.Symbol ?? "",
                product.Unit?.QuantityDecimals ?? 3, product.RequiresEgaisMark, IsAlcohol(product)),
            new BasketPrice(quote.Price.Id, quote.Price.AmountKopecks, quote.Price.IncludesVat, quote.VatRate.Code,
                quote.VatRate.Treatment, quote.VatRate.RateBasisPoints, quote.Price.DiscountBasisPoints), quantityMilli, epoch, mark,
            markingCode);
    }

    internal static bool IsAlcohol(ProductDetails product) =>
        product.RequiresEgaisMark || product.EgaisAlcohol || product.Profile?.Alcohol is not null;

    private BasketLine Replace(int index, BasketProduct product, BasketPrice price, long quantityMilli, string epoch,
        string? mark = null, BasketMarkingCode? markingCode = null)
    {
        var step = product.RequiresEgaisMark ? 1000 : product.QuantityDecimals switch { 0 => 1000, 1 => 100, 2 => 10, _ => 1 };
        if (quantityMilli is <= 0 or > MaxQuantityMilli || quantityMilli % step != 0)
        {
            throw new BasketException(BasketError.InvalidQuantity);
        }

        var marks = index >= 0 ? _lines[index].EgaisMarks : null;
        if (mark is not null)
        {
            marks = Array.AsReadOnly([.. marks ?? [], mark]);
        }
        if (quantityMilli < (marks?.Count ?? 0) * 1000L)
        {
            throw new BasketException(BasketError.EgaisQuantityBelowScanned);
        }
        var markingCodes = index >= 0 ? _lines[index].MarkingCodes : null;
        if (markingCode is not null)
        {
            markingCodes = Array.AsReadOnly([.. markingCodes ?? [], markingCode]);
        }
        if (markingCodes is not null && quantityMilli != markingCodes.Count * 1000L)
        {
            throw new BasketException(BasketError.MarkingQuantityFromScans);
        }

        var (total, vat, discount) = RegisterLinePricing.Calculate(price.AmountKopecks, quantityMilli,
            price.IncludesVat, price.VatRateBasisPoints, price.DiscountBasisPoints);
        var previousSubtotal = index >= 0 ? _lines[index].TotalKopecks + _lines[index].DiscountKopecks : 0;
        if (total + discount > long.MaxValue - (TotalKopecks + DiscountKopecks - previousSubtotal))
        {
            throw new BasketException(BasketError.AmountTooLarge);
        }

        var line = new BasketLine(product, price, quantityMilli, (long)total, (long)vat, (long)discount, EgaisMarks: marks,
            MarkingCodes: markingCodes);
        var lines = new List<BasketLine>(_lines);
        if (index >= 0)
        {
            lines[index] = line;
        }
        else
        {
            lines.Add(line);
        }

        ApplyLines(lines, epoch);
        return line;
    }

    private void ApplyLines(List<BasketLine> lines, string epoch)
    {
        SaveHeldSnapshot(lines, BonusCard);
        ResetAgeCheck();
        _lines.Clear();
        _lines.AddRange(lines);
        CatalogEpoch = epoch;
    }

    private void SaveHeldSnapshot(List<BasketLine> lines, BasketBonusCard? bonusCard)
    {
        if (Held is { } held)
        {
            _cache.UpdateHeldBasket(this, held, lines, bonusCard);
            Held = held with { Revision = held.Revision + 1 };
        }
    }
}

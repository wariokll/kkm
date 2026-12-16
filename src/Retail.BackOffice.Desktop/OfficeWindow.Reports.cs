using System.Globalization;
using System.Net;
using System.Text;
using Avalonia.Interactivity;
using Retail.Inventory.V1;
using Retail.Pricing;

namespace Retail.BackOffice.Desktop;

public partial class OfficeWindow
{
    private StockItem[] stock = [];
    private StockItem Selected => (Balances.SelectedItem as Choice<StockItem>)?.Value ?? throw new FormatException("Выберите товар.");

    private void LoadStock(object? sender, RoutedEventArgs e) => Run(async () =>
    {
        stock = await Api.StockAsync(Location);
        FilterStock();
    });

    private IEnumerable<StockItem> Filtered()
    {
        var query = Search.Text?.Trim() ?? "";
        return stock.Where(r => r.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || r.Barcode.Contains(query)
            || r.Barcodes.Any(b => b.Contains(query)));
    }

    private void FilterStock()
    {
        var data = Filtered().Select(r => new Choice<StockItem>(r,
            $"{r.QuantityMilli / 1000m:0.###} {r.UnitSymbol}   ·   {r.Name}   ·   {r.Barcode}")).ToArray();
        Balances.SelectedIndex = -1;
        Balances.ItemsSource = data;
        ClearLotList();
        if (stock.Length != 0 || active != null) StatusLine.Text = $"Показано позиций: {data.Length} из {stock.Length}.";
    }

    private void LoadLots(object? sender, RoutedEventArgs e) => Run(async () =>
    {
        var warehouse = Location;
        var product = Selected;
        var balance = await Api.StockApi.GetBalanceAsync(new() { WarehouseId = warehouse, ProductId = product.ProductId }, Api.Call);
        ShowLots(warehouse, product, balance);
    });

    private void ShowLots(string warehouse, StockItem product, GetBalanceReply balance)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var rows = balance.Lots.OrderBy(l => l.ExpirationDate == "").ThenBy(l => l.ExpirationDate).Select(l =>
        {
            var expiry = DateOnly.TryParseExact(l.ExpirationDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
                ? (end < today ? "Просрочено" : end == today ? "Истекает сегодня" : $"Осталось дней: {end.DayNumber - today.DayNumber}")
                    + $"   ·   {end:dd.MM.yyyy}" : "Срок не задан";
            return new Choice<StockLot>(l,
                $"{expiry}   ·   партия {l.LotId}   ·   {l.QuantityMilli / 1000m:0.###} × {l.UnitCostKopecks / 100m:N2} ₽");
        }).ToArray();
        lotsFor = (warehouse, product.ProductId);
        Lots.ItemsSource = rows;
        UpdateLotWriteOffAction();
        StatusLine.Text = $"{product.Name}: партий {rows.Length}, учётный остаток {balance.QuantityMilli / 1000m:0.###}.";
    }

    private async Task Save(string name, string text)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new() { SuggestedFileName = name });
        if (file == null) { StatusLine.Text = "Сохранение отменено."; return; }
        await using var stream = await file.OpenWriteAsync();
        if (stream.CanSeek) stream.SetLength(0);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(true));
        await writer.WriteAsync(text);
        StatusLine.Text = $"Сохранено: {file.Name}";
    }

    internal static string CsvField(string input)
    {
        var first = input.TrimStart().FirstOrDefault();
        if (first is '=' or '+' or '-' or '@' || input.StartsWith('\t') || input.StartsWith('\r'))
            input = "'" + input;
        return "\"" + input.Replace("\"", "\"\"") + "\"";
    }

    private void ExportStock(object? sender, RoutedEventArgs e) => Run(async () =>
    {
        if (!Filtered().Any()) throw new FormatException("Сначала загрузите остатки и проверьте фильтр.");
        StringBuilder csv = new("Склад;Товар;Штрихкод;Количество;Ед.;UUID товара\r\n");
        var ru = CultureInfo.GetCultureInfo("ru-RU");
        foreach (var r in Filtered())
            csv.AppendLine(string.Join(';', CsvField(Warehouse.SelectedItem!.ToString()!), CsvField(r.Name), CsvField(r.Barcode),
                (r.QuantityMilli / 1000m).ToString("0.###", ru), CsvField(r.UnitSymbol), CsvField(r.ProductId)));
        await Save($"Остатки-{DateTime.Today:yyyy-MM-dd}.csv", csv.ToString());
    });

    internal static string LabelPage(StockItem row, GetProductPriceReply actual, string type, string date)
    {
        var price = actual.Price;
        var amount = RegisterLinePricing.Calculate(price.AmountKopecks, 1000, price.IncludesVat,
            actual.VatRate.RateBasisPoints, price.DiscountBasisPoints).Total / 100m;
        static string E(string value) => WebUtility.HtmlEncode(value);
        return $$"""
            <!doctype html><html lang="ru"><meta charset="utf-8"><title>Ценник</title>
            <style>@page{margin:5mm}body{font-family:Arial,sans-serif;margin:0}article{width:64mm;
            padding:3mm;border:1px dashed #555;overflow-wrap:anywhere}h1{font-size:14pt;margin:0}
            p{margin:2mm 0}strong{font-size:25pt}footer{font-size:9pt}</style>
            <article><h1>{{E(row.Name)}}</h1>
            <p><strong>{{amount.ToString("N2", CultureInfo.GetCultureInfo("ru-RU"))}} ₽</strong> {{E(row.UnitSymbol)}}</p>
            <footer>{{E(row.Barcode)}} · {{E(type)}} · {{E(date)}}</footer></article></html>
            """;
    }

    private void SaveLabel(object? sender, RoutedEventArgs e) => Run(async () =>
    {
        if (LabelPrice.SelectedItem is not Choice<string> type) throw new FormatException("Выберите тип цены.");
        var row = Selected;
        var date = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var actual = await Api.Pricing.GetProductPriceAsync(new()
        {
            ProductId = row.ProductId, PriceTypeId = type.Value, AsOf = date
        }, Api.Call);
        await Save($"Ценник-{date}.html", LabelPage(row, actual, type.Label, date));
    });

    private void Inspect(object? sender, RoutedEventArgs e) => Run(async () =>
    {
        AuditRows.ItemsSource = null;
        DocumentInfo.Text = "";
        var id = DocumentId.Text?.Trim() ?? "";
        if (!Guid.TryParseExact(id, "D", out _)) throw new FormatException("Введите полный UUID документа.");
        var doc = await Api.StockApi.GetDocumentAsync(new() { DocumentId = id }, Api.Call);
        var party = (await Api.StockApi.GetDocumentCounterpartyAsync(new() { DocumentId = id }, Api.Call)).Counterparty;
        var kind = doc.Kind switch
        {
            InventoryDocumentKind.InventoryCount => "Инвентаризация",
            InventoryDocumentKind.Receipt => "Поступление",
            InventoryDocumentKind.Sale => "Реализация",
            InventoryDocumentKind.WriteOff => "Списание",
            InventoryDocumentKind.CustomerReturn => "Возврат покупателя",
            InventoryDocumentKind.SupplierReturn => "Возврат поставщику",
            InventoryDocumentKind.Transfer => "Перемещение",
            InventoryDocumentKind.Revaluation => "Переоценка",
            InventoryDocumentKind.Reversal => "Сторно",
            _ => "Документ"
        };
        DocumentInfo.Text = $"{kind}   ·   {(doc.Status == InventoryDocumentStatus.Posted ? "проведён" : "не активен")}   ·   {doc.PostedAtUtc}";
        List<string> rows = [$"Документ: {doc.Id}", party == null ? "Контрагент не указан" : $"Контрагент: {party.Name}   ·   ИНН {party.TaxId}"];
        if (doc.ReversesDocumentId != "") rows.Add($"Сторнирует документ: {doc.ReversesDocumentId}");
        if (doc.ReversedByDocumentId != "") rows.Add($"Сторнирован документом: {doc.ReversedByDocumentId}");
        if (doc.ReturnOfDocumentId != "") rows.Add($"Возврат по документу: {doc.ReturnOfDocumentId}");
        if (doc.Kind == InventoryDocumentKind.InventoryCount)
        {
            var count = await Api.StockApi.GetInventoryCountAsync(new() { DocumentId = id }, Api.Call);
            foreach (var line in count.Lines)
            {
                var diff = line.CountedQuantityMilli - line.BookQuantityMilli;
                rows.Add($"{line.ProductId}   ·   учёт {line.BookQuantityMilli / 1000m:0.###} → факт {line.CountedQuantityMilli / 1000m:0.###}   ·   {diff / 1000m:+0.###;-0.###;0}");
            }
        }
        if (doc.Kind == InventoryDocumentKind.Revaluation)
        {
            var change = await Api.Pricing.GetRevaluationAsync(new() { DocumentId = id }, Api.Call);
            rows.AddRange(change.Lines.Select(l => $"{l.ProductId}   ·   {l.PreviousAmountKopecks / 100m:N2} → {l.NewAmountKopecks / 100m:N2} ₽"));
        }
        AuditRows.ItemsSource = rows;
        StatusLine.Text = "Данные на момент запроса.";
    });

    private void Vat(object? sender, RoutedEventArgs e) => Run(async () =>
    {
        var data = await Api.Pricing.ListVatRatesAsync(new(), Api.Call);
        DocumentInfo.Text = "История ставок НДС";
        AuditRows.ItemsSource = data.Rates.Select(r => $"{r.EffectiveFrom}   ·   {r.Code}   ·   {r.Name}   ·   " +
            (r.Treatment == VatTreatment.WithoutVat ? "без НДС" : $"{r.RateBasisPoints / 100m:0.##}%")).ToArray();
        StatusLine.Text = $"Записей: {data.Rates.Count}.";
    });
}

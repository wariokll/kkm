using Avalonia.Interactivity;
using Retail.Inventory.V1;
using Retail.Reception.V1;

namespace Retail.BackOffice.Desktop;

public partial class OfficeWindow
{
    private ReceptionRecord? invoice;
    private ProductDetails? foundProduct;
    private ReceptionRecord? verified;

    private static string Label(string state) => state switch
    {
        "not_required" => "не требуется",
        "manual_review_required" => "нужна проверка",
        "pending" => "ожидает приёмки",
        "posted" => "проведено",
        "reversed" => "Сторнировано",
        "unsigned_import" => "импорт без подписи",
        "simulated" => "эмуляция",
        "imported" => "импортировано",
        "" => "нет данных",
        _ => state
    };

    private void ClearInvoice()
    {
        invoice = null;
        InvoiceTitle.Text = "Выберите документ";
        InvoiceLines.ItemsSource = null;
        Systems.Text = Scans.Text = Barcode.Text = "";
        Mapping.IsVisible = CheckArea.IsVisible = CheckActions.IsVisible = false;
        ClearMap();
        ClearScan();
    }

    private void ClearMap()
    {
        foundProduct = null;
        Found.Text = "";
        MapButton.IsEnabled = false;
    }

    private void ClearScan()
    {
        verified = null;
        AcceptButton.IsEnabled = false;
        Variance.ItemsSource = null;
    }

    private void LoadReceipts(object? sender, RoutedEventArgs e) => Run(RefreshJournal);

    private async Task RefreshJournal()
    {
        ClearInvoice();
        Invoices.ItemsSource = null;
        var list = await Api.ReceiptsAsync(Location);
        Invoices.ItemsSource = list.Select(r => new Choice<string>(r.Id,
            $"№ {r.SupplierDocumentNumber}  ·  {Label(r.Status)}\n{r.SupplierReference} {(r.Simulation ? "· Эмуляция" : "")}")).ToArray();
        Inbox.Text = $"Входящие: {list.Length}   ·   Ожидают приёмки: {list.Count(r => r.Status == "pending" && !r.Simulation)}";
        StatusLine.Text = list.Length == 0 ? "Документов для выбранного склада нет." : "Выберите документ для просмотра статусов.";
    }

    private async Task OpenInvoice(string id)
    {
        ClearInvoice();
        var record = await Api.Reception.GetReceiptAsync(new() { Id = id }, Api.Call);
        if (record.WarehouseId != Location || record.Id != id) throw new FormatException("Склад или документ изменился. Обновите журнал.");
        invoice = record;
        InvoiceTitle.Text = $"№ {record.SupplierDocumentNumber}   ·   {Label(record.Status)}" + (record.Simulation ? "   ·   ЭМУЛЯЦИЯ" : "");
        Systems.Text = $"ЭДО: {Label(record.EdoStatus)}     ЕГАИС: {Label(record.EgaisStatus)}\n" +
            $"Честный знак: {Label(record.MarkingStatus)}     Меркурий: {Label(record.MercuryStatus)}";
        InvoiceLines.ItemsSource = record.Lines.Select(l => new Choice<string>(l.SupplierSku,
            $"{l.SupplierSku}   ·   {l.QuantityMilli / 1000m:0.###} × {l.UnitCostKopecks / 100m:N2} ₽   {l.ExpirationDate}\n" +
            (record.ProductIds.TryGetValue(l.SupplierSku, out var product) ? $"Товар: {product}" : "Не сопоставлено"))).ToArray();
        CheckArea.IsVisible = CheckActions.IsVisible = Api.Rights.Clerk && record.Status == "pending";
        Mapping.IsVisible = CheckArea.IsVisible && !record.Simulation;
        StatusLine.Text = record.StockDocumentId != "" ? $"Складской документ: {record.StockDocumentId}" : $"Приёмка: {record.Id}";
    }

    private void FindProduct(object? sender, RoutedEventArgs e) => Run(async () =>
    {
        ClearMap();
        if (InvoiceLines.SelectedItem is not Choice<string> item) throw new FormatException("Выберите позицию поставщика.");
        if (invoice!.ProductIds.ContainsKey(item.Value)) throw new FormatException("Эта позиция уже сопоставлена.");
        var product = await Api.StockApi.FindProductByBarcodeAsync(new() { Barcode = Barcode.Text?.Trim() ?? "" }, Api.Call);
        foundProduct = product;
        Found.Text = $"{item.Value} → {product.Name} · {product.PrimaryBarcode}";
        MapButton.IsEnabled = true;
        StatusLine.Text = "Проверьте соответствие. Оно сохранится для следующих документов поставщика.";
    });

    private void MapProduct(object? sender, RoutedEventArgs e) => Run(async () =>
    {
        if (invoice == null || foundProduct == null || InvoiceLines.SelectedItem is not Choice<string> line)
            throw new FormatException("Выберите позицию и найдите товар.");
        await Api.Reception.MapSupplierProductAsync(new()
        {
            SupplierId = invoice.SupplierId, SupplierSku = line.Value, ProductId = foundProduct.Id
        }, Api.Call);
        await OpenInvoice(invoice.Id);
        StatusLine.Text = "Сопоставление сохранено. Выполните сверку заново.";
    });

    private void CheckInvoice(object? sender, RoutedEventArgs e) => Run(async () =>
    {
        ClearScan();
        if (invoice == null) throw new FormatException("Выберите документ.");
        var actual = new Dictionary<string, long>();
        foreach (var row in Scan.Read(Scans.Text ?? "", Operation.WriteOff))
        {
            var product = await Api.StockApi.FindProductByBarcodeAsync(new() { Barcode = row.Barcode }, Api.Call);
            actual[product.Id] = checked(actual.GetValueOrDefault(product.Id) + row.Quantity);
        }
        var result = ReceiptReview.Compare(invoice, actual);
        Variance.ItemsSource = result.Rows;
        if (result.CanPost) verified = invoice.Clone();
        AcceptButton.IsEnabled = result.CanPost;
        StatusLine.Text = result.CanPost ? "Количество совпадает. Проверьте цены и подтвердите приёмку." : "Проведение заблокировано. Проверьте результат сверки.";
    });

    private void PostInvoice(object? sender, RoutedEventArgs e) => Run(async () =>
    {
        if (verified == null || verified.WarehouseId != Location) throw new FormatException("Повторите сверку.");
        var current = await Api.Reception.GetReceiptAsync(new() { Id = verified.Id }, Api.Call);
        if (!verified.Equals(current))
        {
            await OpenInvoice(verified.Id);
            throw new FormatException("Документ изменился. Проверьте его повторно.");
        }
        var record = await Api.Reception.PostInvoiceAsync(new() { Id = verified.Id }, Api.Call);
        ClearScan();
        DocumentId.Text = record.StockDocumentId;
        stock = [];
        FilterStock();
        await RefreshJournal();
        StatusLine.Text = $"Приёмка: {Label(record.Status)}   ·   {record.StockDocumentId}";
    });
}

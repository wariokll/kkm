using Avalonia.Interactivity;
using Retail.Inventory.V1;
using Retail.Reception.V1;

namespace Retail.BackOffice.Desktop;

public partial class OfficeWindow
{
    private ReceptionRecord[]? receptionJournal;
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
        Systems.Text = ReceptionNextStep.Text = Scans.Text = Barcode.Text = "";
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

    private void ClearReceptionJournal()
    {
        receptionJournal = null;
        ClearInvoice();
        Invoices.ItemsSource = null;
        Inbox.Text = "Входящие документы";
    }

    private async Task RefreshJournal()
    {
        ClearReceptionJournal();
        receptionJournal = await Api.ReceiptsAsync(Location);
        RefreshReceptionView();
    }

    private void RefreshReceptionView()
    {
        if (receptionJournal is not { } journal) return;
        ClearInvoice();
        Invoices.SelectedIndex = -1;
        var actionOnly = ReceptionFilter.SelectedIndex == 1;
        var rows = ReceptionQueue.Select(journal, actionOnly);
        Invoices.ItemsSource = rows.Select(row =>
        {
            var r = row.Record;
            var hint = row.Action.Category switch
            {
                ReceptionTask.Ordinary => "\nНужна сверка и приёмка",
                ReceptionTask.Specialized => $"\nНужна проверка: {row.Action.Systems}",
                _ => r.Simulation ? "\nЭмуляция" : ""
            };
            return new Choice<string>(r.Id, $"№ {r.SupplierDocumentNumber}  ·  {Label(r.Status)}{hint}\n{r.SupplierReference}");
        }).ToArray();
        var actionCount = actionOnly ? rows.Length : rows.Count(row => row.Action.Category != ReceptionTask.None);
        Inbox.Text = $"Документы: {journal.Length}   ·   Требуют действия: {actionCount}";
        StatusLine.Text = rows.Length > 0 ? "Выберите документ для просмотра статусов и следующего шага."
            : actionOnly ? "На выбранном складе нет документов, требующих действия."
            : "Документов для выбранного склада нет.";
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
        var action = ReceptionQueue.ActionFor(record);
        ReceptionNextStep.Text = action.Detail(record, Api.Rights.Clerk);
        CheckArea.IsVisible = CheckActions.IsVisible = Api.Rights.Clerk && action.Category == ReceptionTask.Ordinary;
        Mapping.IsVisible = Api.Rights.Clerk && action.Category != ReceptionTask.None;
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
        if (ReceptionQueue.ActionFor(invoice).Category != ReceptionTask.Ordinary)
            throw new FormatException("Обычная сверка и проведение недоступны для этого документа.");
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

using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Retail.Inventory.V1;

namespace Retail.Register.Desktop;

public partial class StockWindow
{
    private void OnRegisterViewportChanged(object? sender, SizeChangedEventArgs args)
    {
        if (RegisterRoot is null) return;
        var compact = args.NewSize.Height < 500;
        RegisterRoot.Margin = new Thickness(compact ? 4 : 10);
        RegisterRoot.RowSpacing = compact ? 2 : 4;
        StockPanel.RowSpacing = compact ? 2 : 5;
        RegisterTopbar.Padding = new Thickness(10, compact ? 1 : 4);
        RegisterCheckoutGrid.RowSpacing = compact ? 3 : 6;
        CatalogCard.Padding = BasketCard.Padding = new Thickness(compact ? 3 : 8);
        CatalogLayout.RowSpacing = BasketLayout.RowSpacing = compact ? 2 : 5;
        CatalogModeHint.IsVisible = BasketHeading.IsVisible = !compact;
        RegisterBottomStatus.MaxHeight = compact ? 26 : 52;
    }

    private void OnRegisterTabChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (ReferenceEquals(sender, args.Source) && _session is not null
            && ReferenceEquals(RegisterTabs?.SelectedItem, RegisterCheckoutTab))
        {
            FocusInput();
        }
    }

    private sealed record RecentItem(string Id, string Barcode, string Name);
    private RegisterSession? _recentSession;
    private readonly List<RecentItem> _recentItems = [];

    private void FocusInput() => (EgaisMode.IsChecked == true ? EgaisMarkInput : Search).Focus();

    internal bool RestoreScannerAfterNumber(TextBox field)
    {
        if (!ReferenceEquals(RegisterTabs.SelectedItem, RegisterCheckoutTab) || field.Name is not
            ("Search" or "AddQuantity" or "BasketQuantity" or "BonusPayment" or "CashReceived")) return false;
        FocusInput();
        if (ReferenceEquals(Search, field)) field.CaretIndex = field.Text?.Length ?? 0;
        return true;
    }

    private void OnRegisterEgaisMode(object? sender, RoutedEventArgs args)
    {
        UpdateScanMode();
        FocusInput();
    }

    private void UpdateScanMode()
    {
        var egais = EgaisMode.IsChecked == true;
        EgaisMarkInput.IsVisible = ApplyEgaisMarkButton.IsVisible = egais;
        Search.IsVisible = RegisterClearSearch.IsVisible = !egais;
        CatalogModeHint.Text = egais ? "ЕГАИС · СКАНИРУЙТЕ МАРКУ" : "ТОВАРЫ · КОД ИЛИ ВЫБОР";
        AddProductButton.IsEnabled = OpenRegisterCatalog.IsEnabled = !egais && CanEditBasket;
    }

    private async void OnOpenRegisterCatalog(object? sender, RoutedEventArgs args)
    {
        if (_busy || EgaisMode.IsChecked == true || !CanEditBasket || _session is not { } session || _cache is not { } cache)
            return;
        try
        {
            var warehouse = (WarehousePicker.SelectedItem as Warehouse)?.Id ?? "";
            var hasCatalog = cache.HasCatalog(session.Origin);
            IReadOnlyList<StockItem> LoadPage(int page)
            {
                var offset = checked(page * RegisterCatalogBrowse.PageSize);
                return hasCatalog ? cache.FindCatalogStock(session.Origin, warehouse, "", offset, RegisterCatalogBrowse.PageSize + 1)
                    : warehouse == "" ? [] : cache.Find(session.Origin, warehouse, "", offset, RegisterCatalogBrowse.PageSize + 1);
            }
            var dialog = new RegisterCatalogBrowse(LoadPage, () => RecentStock(session, cache, warehouse, hasCatalog));
            RegisterNumberEntry.FitHeight(dialog, this);
            var selected = await dialog.ShowDialog<StockItem?>(this);
            if (!ReferenceEquals(_session, session)) return;
            if (selected is not null && warehouse == ((WarehousePicker.SelectedItem as Warehouse)?.Id ?? "") && CanEditBasket)
            {
                Search.Clear();
                CatalogEmpty.IsVisible = false;
                var row = MakeCatalogRow(selected, warehouse != "" && (!hasCatalog || cache.HasCatalogStockSnapshot(session.Origin, warehouse)));
                StockResults.ItemsSource = new[] { row };
                StockResults.SelectedItem = row;
                BasketMessage.Text = "Товар выбран. Проверьте количество и нажмите «Добавить».";
            }
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            BasketMessage.Text = "Не удалось открыть каталог. Попробуйте обновить данные.";
        }
        FocusInput();
    }

    private void RememberProduct(RegisterSession session, BasketProduct product, string barcode)
    {
        PrepareRecents(session);
        _recentItems.RemoveAll(item => item.Id == product.Id);
        _recentItems.Insert(0, new RecentItem(product.Id, barcode, product.Name));
        if (_recentItems.Count > 8) _recentItems.RemoveAt(8);
    }

    private void PrepareRecents(RegisterSession session)
    {
        if (ReferenceEquals(_recentSession, session)) return;
        _recentSession = session;
        _recentItems.Clear();
    }

    private IReadOnlyList<StockItem> RecentStock(RegisterSession session, StockCache cache, string warehouse, bool catalog)
    {
        var result = new List<StockItem>(8);
        foreach (var item in _recentItems)
        {
            var key = item.Barcode.Length == 0 ? item.Name : item.Barcode;
            var rows = catalog ? cache.FindCatalogStock(session.Origin, warehouse, key)
                : warehouse == "" ? [] : cache.Find(session.Origin, warehouse, key);
            if (rows.FirstOrDefault(row => row.ProductId == item.Id) is { } current)
                result.Add(current);
        }
        return result;
    }

    private void OnClearSearch(object? sender, RoutedEventArgs args)
    {
        Search.Clear();
        Search.Focus();
    }

    // Only fills the field. The cashier still confirms payment with «Наличными».
    private void OnUseExactCash(object? sender, RoutedEventArgs args)
    {
        if (_busy || !TakeCash.IsEnabled || _basket is not { } basket)
        {
            return;
        }

        var bonus = 0L;
        if (basket.BonusCard is not null && !string.IsNullOrWhiteSpace(BonusPayment.Text)
            && (!TryReadCash(BonusPayment.Text, out bonus) || bonus > basket.MaximumBonusPaymentKopecks))
        {
            BasketMessage.Text = "Сначала укажите доступную сумму оплаты бонусами.";
            return;
        }
        CashReceived.Text = ((basket.TotalKopecks - bonus) / 100m).ToString("F2", Russian);
    }

    private async Task<bool> ConfirmRegisterActionAsync(string title, string message, string action)
    {
        if (_busy || _session is not { } session) return false;

        SetBusy(true);
        try
        {
            return await TouchActionConfirmation.ShowAsync(this, title, message, action)
                && ReferenceEquals(_session, session) && await EnsureLocalRegisterAccessAsync(session);
        }
        finally
        {
            SetBusy(false);
        }
    }
}

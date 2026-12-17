using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Retail.Inventory.V1;

namespace Retail.Register.Desktop;

public partial class StockWindow
{
    private bool _compactPayment;

    private void OnRegisterViewportChanged(object? sender, SizeChangedEventArgs args)
    {
        if (RegisterRoot is null || PaymentBar is null) return;
        var compact = args.NewSize.Height < 560 || args.NewSize.Width < 790;
        Search.PlaceholderText = compact ? "Штрихкод" : "Сканируйте или введите штрихкод";
        // Keep the paid-work screen and queue in one row on the smallest touch monitor.
        RegisterReceiptQueueTab.Header = compact ? "Очередь" : "Очередь чеков";
        RegisterRoot.Margin = new Thickness(compact ? 4 : 16);
        RegisterRoot.RowSpacing = compact ? 2 : 4;
        StockPanel.RowSpacing = 0;
        RegisterTopbar.Padding = new Thickness(compact ? 8 : 16, compact ? 2 : 8);
        CatalogCard.Padding = BasketCard.Padding = new Thickness(compact ? 6 : 16, compact ? 3 : 12);
        CatalogLayout.RowSpacing = BasketLayout.RowSpacing = compact ? 3 : 8;
        CatalogModeHint.IsVisible = BasketHeading.IsVisible = !compact;
        RegisterBottomStatus.MaxHeight = compact ? 30 : 52;
        PaymentAmount.ColumnDefinitions = new ColumnDefinitions(compact ? "*" : "Auto,*");
        Grid.SetRow(PaymentTitle, 0);
        Grid.SetRow(BasketTotal, compact ? 1 : 0);
        Grid.SetColumn(BasketTotal, compact ? 0 : 1);
        PaymentAmount.RowDefinitions = new RowDefinitions(compact ? "Auto,Auto" : "Auto");
        BasketTotal.FontSize = compact ? 22 : 28;
        BasketTotal.HorizontalAlignment = compact ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Right;
        TakeCash.FontSize = TakeCard.FontSize = compact ? 13 : 15;
        TakeCash.Padding = TakeCard.Padding = compact ? new Thickness(4) : new Thickness(11, 6);
        foreach (var button in new[] { BonusCardButton, HoldBasketButton, HeldBasketsButton, ClearBasket })
        {
            button.FontSize = compact ? 12 : 13;
            button.Padding = compact ? new Thickness(2, 4) : new Thickness(6, 4);
        }
        CashReceived.Padding = BonusPayment.Padding = compact ? new Thickness(6, 6) : new Thickness(10, 6);
        if (_compactPayment == compact) return;
        _compactPayment = compact;

        // A short display keeps the two scrolling item lists and an attached full-width footer.
        if (compact)
        {
            BasketLayout.Children.Remove(PaymentBar);
            Grid.SetRow(PaymentBar, 0);
            CompactPaymentHost.Children.Add(PaymentBar);
        }
        else
        {
            CompactPaymentHost.Children.Remove(PaymentBar);
            Grid.SetRow(PaymentBar, 4);
            BasketLayout.Children.Add(PaymentBar);
        }
        CompactPaymentHost.IsVisible = compact;
        PaymentBar.Padding = compact ? new Thickness(8, 4) : new Thickness(0, 9, 0, 0);
        PaymentLayout.ColumnDefinitions = new ColumnDefinitions(compact ? "0.85*,2.05*,1.5*" : "*");
        PaymentInputs.ColumnDefinitions = new ColumnDefinitions(compact ? "*,0,Auto" : "*,Auto");
        Grid.SetColumn(UseExactCashButton, compact ? 2 : 1);
        Grid.SetColumn(BonusPayment, compact ? 1 : 0);
        Grid.SetRow(BonusPayment, compact ? 0 : 1);
        Grid.SetColumnSpan(BonusPayment, compact ? 1 : 2);
        // Share the unused third track with the cash input when no loyalty payment applies.
        UpdateCompactCashFields();
        BonusPayment.PropertyChanged -= OnBonusPaymentVisibilityChanged;
        BonusPayment.PropertyChanged += OnBonusPaymentVisibilityChanged;
        PaymentLayout.ColumnSpacing = compact ? 6 : 0;
        PaymentLayout.RowSpacing = compact ? 2 : 6;
        Grid.SetColumnSpan(PaymentWarning, compact ? 3 : 1);
        Grid.SetColumnSpan(BasketDetail, compact ? 3 : 1);
        Grid.SetColumn(PaymentInputs, compact ? 1 : 0);
        Grid.SetRow(PaymentInputs, compact ? 1 : 3);
        Grid.SetColumn(PaymentActions, compact ? 2 : 0);
        Grid.SetRow(PaymentActions, compact ? 1 : 4);
    }

    private void OnBonusPaymentVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == IsVisibleProperty) UpdateCompactCashFields();
    }

    private void UpdateCompactCashFields()
    {
        var bonusOnSameRow = _compactPayment && BonusPayment.IsVisible;
        if (_compactPayment)
            PaymentInputs.ColumnDefinitions[1].Width = bonusOnSameRow ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        UseExactCashButton.Content = bonusOnSameRow ? "=" : "Без сдачи";
        CashReceived.PlaceholderText = bonusOnSameRow ? "Внесено" : "Получено, ₽";
        BonusPayment.PlaceholderText = bonusOnSameRow ? "Бонусы" : "Бонусами";
    }

    private void OnRegisterTabChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (!ReferenceEquals(sender, args.Source) || RegisterReceiptQueueTab is null || RegisterSyncButton is null)
            return;
        var viewingQueue = ReferenceEquals(RegisterTabs?.SelectedItem, RegisterReceiptQueueTab);
        RegisterSyncButton.IsVisible = !viewingQueue;
        if (viewingQueue)
        {
            _ = LoadReceiptQueueAsync(0);
        }
        else
        {
            ResetReceiptQueueView();
            if (_session is not null && ReferenceEquals(RegisterTabs?.SelectedItem, RegisterCheckoutTab))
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
        CatalogModeHint.Text = egais ? "Акцизная марка" : "Товары";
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

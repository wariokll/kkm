using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Grpc.Core;
using Microsoft.Data.Sqlite;
using Retail.Inventory.V1;

namespace Retail.Register.Desktop;

public partial class StockWindow
{
    private SaleBasket? _basket;

    private void LoadPriceTypes()
    {
        if (_session is not { } session || _cache is not { } cache)
        {
            return;
        }

        try
        {
            var previous = _basket?.PriceTypeId ?? (PricePicker.SelectedItem as PriceType)?.Id;
            var types = cache.ListCatalogPriceTypes(session.Origin);
            PricePicker.ItemsSource = types;
            PricePicker.SelectedItem = types.FirstOrDefault(type => type.Id == previous)
                ?? (types.Count == 1 ? types[0] : null);
        }
        catch (SqliteException problem)
        {
            BasketMessage.Text = Describe(problem);
        }
    }

    private async void OnProductSearchKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter)
        {
            args.Handled = true;
            await AddSelectedProductAsync();
        }
        else if (args.Key == Key.Down && StockResults.ItemCount > 0)
        {
            args.Handled = true;
            StockResults.SelectedIndex = 0;
            StockResults.Focus();
        }
    }

    private async void OnCatalogKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter)
        {
            args.Handled = true;
            await AddSelectedProductAsync();
        }
    }

    private async void OnAddProduct(object? sender, RoutedEventArgs args) => await AddSelectedProductAsync();

    private async Task AddSelectedProductAsync()
    {
        if (_session is not { } session || _cache is not { } cache || _busy || !CanEditBasket || EgaisMode.IsChecked == true)
        {
            return;
        }

        if (WarehousePicker.SelectedItem is not Warehouse warehouse)
        {
            BasketMessage.Text = "Выберите склад.";
            return;
        }

        var price = PricePicker.SelectedItem as PriceType;
        if (_basket is null && price is null)
        {
            BasketMessage.Text = "Выберите тип цены из каталога.";
            return;
        }

        var input = Search.Text ?? "";
        if (input.StartsWith("LOT1:", StringComparison.OrdinalIgnoreCase))
        {
            BasketMessage.Text = "Код партии не является штрихкодом товара. Используйте отдельный просмотр партии.";
            return;
        }
        var basket = _basket ?? new SaleBasket(cache, session.Origin, price!.Id, DateOnly.FromDateTime(DateTime.Today), warehouse.Id);
        if (input.StartsWith("]d2", StringComparison.Ordinal) || (input.Length >= 19
            && input.StartsWith("01", StringComparison.Ordinal) && input.AsSpan(16, 2).SequenceEqual("21")))
        {
            await AddMarkingScanAsync(session, basket, input);
            return;
        }

        var term = input.Trim();
        var byBarcode = term.Length != 0 && term.All(char.IsAsciiDigit);
        var selected = StockResults.SelectedItem as CatalogRow
            ?? (StockResults.ItemCount == 1 ? StockResults.Items[0] as CatalogRow : null);
        if (!byBarcode && selected is null)
        {
            BasketMessage.Text = "Выберите товар из результатов поиска.";
            return;
        }

        try
        {
            var quantity = ParseQuantity(AddQuantity.Text);
            var added = byBarcode ? basket.AddBarcode(term, quantity) : basket.AddProduct(selected!.Item.ProductId, quantity);
            _basket = basket;
            RememberProduct(session, added.Product, byBarcode ? term : selected!.Item.Barcode);
            ShowBasket(added.Product.Id);
            BasketMessage.Text = "";
            AddQuantity.Text = "1";
            Search.Clear();
            Search.Focus();
        }
        catch (Exception problem) when (problem is BasketException or SqliteException)
        {
            ShowBasketError(problem);
        }
    }

    private async Task AddMarkingScanAsync(RegisterSession session, SaleBasket basket, string input)
    {
        using var operation = TimedOperation();
        SetBusy(true);
        try
        {
            var scan = await session.ScanMarkingCodeAsync(basket, input, operation.Token);
            if (scan.Line is { } line)
            {
                _basket = basket;
                ShowBasket(line.Product.Id);
                AddQuantity.Text = "1";
                BasketMessage.Text = "Марка проверена и добавлена в корзину.";
            }
            else
            {
                BasketMessage.Text = DescribeMarkingRejection(scan.RejectionReason);
            }
            Search.Clear();
        }
        catch (BasketException problem)
        {
            ShowBasketError(problem);
            Search.SelectAll();
        }
        catch (Exception problem) when (IsOperationError(problem))
        {
            BasketMessage.Text = problem switch
            {
                RpcException { StatusCode: StatusCode.Unavailable or StatusCode.DeadlineExceeded } or OperationCanceledException
                    => "Не удалось связаться с сервисом маркировки. Повторите сканирование.",
                RpcException { StatusCode: StatusCode.InvalidArgument or StatusCode.NotFound }
                    => "Марка не соответствует карточке товара. Обновите каталог.",
                RpcException { StatusCode: StatusCode.FailedPrecondition }
                    => "Для товара не настроена проверка маркировки.",
                _ => Describe(problem)
            };
            Search.SelectAll();
        }
        finally
        {
            SetBusy(false);
            Search.Focus();
        }
    }

    private static string DescribeMarkingRejection(string reason) => reason switch
    {
        "blocked" => "Товар заблокирован для продажи.",
        "expired" => "Срок годности товара истёк.",
        "sold" => "Марка уже выведена из оборота.",
        "not-found" => "Код не найден в системе маркировки.",
        "invalid" or "verification-failed" => "Код маркировки не прошёл проверку.",
        "not-applied" or "not-in-circulation" => "Товар с этой маркой не введён в оборот.",
        "owner-mismatch" => "Марка числится за другим участником оборота.",
        "product-group-mismatch" => "Марка относится к другой товарной группе.",
        _ => "Сервис маркировки отклонил код."
    };

    private void OnBasketSelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        var line = (BasketResults.SelectedItem as BasketRow)?.Line;
        RemoveBasketLine.IsEnabled = line is not null && CanEditBasket;
        BasketQuantity.IsEnabled = SetBasketQuantity.IsEnabled = RemoveBasketLine.IsEnabled && line!.MarkingCodes is null;
        BasketQuantity.Text = line is null ? "" : FormatQuantity(line.QuantityMilli);
        RefreshLotPreview();
    }

    private void OnSetBasketQuantity(object? sender, RoutedEventArgs args) => EditBasketQuantity();

    private void EditBasketQuantity()
    {
        if (!CanEditBasket || _basket is not { } basket || BasketResults.SelectedItem is not BasketRow row)
        {
            return;
        }

        try
        {
            basket.SetQuantity(row.Line.Product.Id, ParseQuantity(BasketQuantity.Text));
            ShowBasket(row.Line.Product.Id);
            BasketMessage.Text = "";
        }
        catch (Exception problem) when (problem is BasketException or SqliteException)
        {
            ShowBasketError(problem);
        }
    }

    private void OnRemoveBasketLine(object? sender, RoutedEventArgs args)
    {
        if (CanEditBasket && _basket is { } basket && BasketResults.SelectedItem is BasketRow row)
        {
            try
            {
                basket.Remove(row.Line.Product.Id);
                ShowBasket();
                BasketMessage.Text = "";
            }
            catch (Exception problem) when (problem is BasketException or SqliteException)
            {
                ShowBasketError(problem);
            }
        }
    }

    private async void OnClearBasket(object? sender, RoutedEventArgs args)
    {
        if (_busy || !CanEditBasket || _session is not { } session || _basket is not { } basket
            || !await EnsureLocalRegisterAccessAsync(session))
        {
            return;
        }

        var receiptId = basket.ReceiptId;
        if (!await ConfirmRegisterActionAsync("Отменить чек?", "Позиции неоплаченного чека будут удалены.", "Отменить чек")
            || !ReferenceEquals(_basket, basket) || basket.ReceiptId != receiptId || !CanEditBasket)
        {
            return;
        }

        try
        {
            basket.Clear();
            ShowBasket();
            BasketMessage.Text = "Неоплаченный чек отменён.";
            Search.Focus();
        }
        catch (Exception problem) when (problem is BasketException or SqliteException)
        {
            ShowBasketError(problem);
        }
    }

    private void ShowBasketError(Exception problem)
    {
        if (problem is BasketException { Error: BasketError.HeldBasketChanged })
        {
            _basket = null;
            ShowBasket();
        }

        BasketMessage.Text = DescribeBasket(problem);
    }

    private void ShowBasket(string? selectedId = null)
    {
        if (_basket is { Lines.Count: 0 })
        {
            _basket = null;
        }

        if (_basket is null)
        {
            CashReceived.Clear();
        }

        var rows = _basket?.Lines.Select(line => new BasketRow(line,
            $"{FormatQuantity(line.QuantityMilli)} {line.Product.Unit}"
            + (line.DiscountKopecks > 0 ? $"   Скидка {FormatMoney(line.DiscountKopecks)}" : "")
            + (line.Product.RequiresEgaisMark ? $"   Марки {line.EgaisMarks?.Count ?? 0}/{FormatQuantity(line.QuantityMilli)}" : "")
            + (line.MarkingCodes is { } marks ? $"   Проверено марок: {marks.Count}" : ""), FormatMoney(line.TotalKopecks))).ToArray() ?? [];
        BasketResults.ItemsSource = rows;
        BasketEmpty.IsVisible = rows.Length == 0;
        BasketResults.SelectedItem = rows.FirstOrDefault(row => row.Line.Product.Id == selectedId);
        var editable = CanEditBasket;
        ClearBasket.IsEnabled = HoldBasketButton.IsEnabled = BonusCardButton.IsEnabled = editable && rows.Length > 0;
        AddProductButton.IsEnabled = OpenRegisterCatalog.IsEnabled = editable && EgaisMode.IsChecked != true;
        EgaisMarkInput.IsEnabled = ApplyEgaisMarkButton.IsEnabled = editable;
        HeldBasketsButton.IsEnabled = editable && rows.Length == 0;
        UpdateCashControls();
        PricePicker.IsEnabled = WarehousePicker.IsEnabled = editable && rows.Length == 0;
        BonusPayment.IsVisible = _basket?.BonusCard is not null;
        if (!BonusPayment.IsVisible)
        {
            BonusPayment.Clear();
        }
        ShowBasketAmounts();
    }

    private void OnBonusPaymentChanged(object? sender, TextChangedEventArgs args)
    {
        if (_basket is not null)
        {
            ShowBasketAmounts();
        }
    }

    private void ShowBasketAmounts()
    {
        BasketTotal.Text = FormatMoney(_basket?.TotalKopecks ?? 0);
        PaymentTitle.Text = "К оплате";
        BasketDetail.Text = "";
        PaymentWarning.IsVisible = LotPreviewBlocksPayment || _basket?.HasMarkingCodes == true && !CanPayMarkedCash;
        PaymentWarning.Text = LotPreviewBlocksPayment ? LotPreviewPaymentUnavailable : PaymentWarning.IsVisible ? MarkingPaymentUnavailable : "";
        RefreshLotPreview();
        if (_basket is not { } basket) return;

        var detail = $"НДС {FormatMoney(basket.VatKopecks)}";
        if (basket.DiscountKopecks > 0) detail += $" · Скидка {FormatMoney(basket.DiscountKopecks)}";
        if (basket.BonusCard is { } card)
        {
            var bonus = TryReadCash(BonusPayment.Text, out var amount) && amount <= basket.MaximumBonusPaymentKopecks ? amount : 0;
            detail += $" · {card.CustomerName} · К начислению {FormatBonus(basket.EstimateBonus(bonus))}";
            if (bonus > 0)
            {
                PaymentTitle.Text = "Наличными к оплате";
                BasketTotal.Text = FormatMoney(basket.TotalKopecks - bonus);
                detail = $"Из {FormatMoney(basket.TotalKopecks)} · бонусы {FormatBonus(bonus)} · {detail}";
            }
        }
        BasketDetail.Text = detail;
    }

    private void ResetBasket()
    {
        _pendingEgaisPayment = false;
        EgaisMode.IsChecked = false;
        UpdateScanMode();
        _recentSession = null;
        _recentItems.Clear();
        SetPendingCardSale(null);
        _basket = null;
        ShowBasket();
        PricePicker.ItemsSource = null;
        BasketMessage.Text = "";
        AddQuantity.Text = "1";
        EgaisMarkInput.Clear();
        CashReceived.Clear();
        _lastPaidReceipt = null;
        _fiscalProblem = null;
        CashQueueMessage.Text = "";
        ShowRefundPayout(null);
        ShowUnapprovedReturn(null);
    }

    internal static long ParseQuantity(string? text)
    {
        if (!decimal.TryParse(text?.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var units) || units is <= 0 or > 1_000_000_000
            || units * 1000 != decimal.Truncate(units * 1000))
        {
            throw new BasketException(BasketError.InvalidQuantity);
        }

        return (long)(units * 1000);
    }

    private static string FormatQuantity(long milli) => (milli / 1000m).ToString("0.###", Russian);

    private static string FormatMoney(decimal kopecks) => $"{(kopecks / 100m).ToString("N2", Russian)} ₽";

    internal static string FormatBonus(long kopecks) => (kopecks / 100m).ToString("N2", Russian);

    private static string DescribeBasket(Exception problem) => problem switch
    {
        BasketException { Error: BasketError.ProductNotFound } => "Товар не найден в каталоге.",
        BasketException { Error: BasketError.PriceUnavailable } => "Для товара нет действующей цены и ставки НДС выбранного типа.",
        BasketException { Error: BasketError.InvalidQuantity } => "Проверьте количество и точность единицы товара.",
        BasketException { Error: BasketError.TooManyProducts } => "В черновике допускается до 100 разных товаров.",
        BasketException { Error: BasketError.AmountTooLarge } => "Сумма превышает допустимый размер.",
        BasketException { Error: BasketError.CatalogChanged } => "Каталог заменён. Соберите корзину заново.",
        BasketException { Error: BasketError.InvalidHeldBasket } => "Проверьте выбранный склад и права кассира.",
        BasketException { Error: BasketError.HeldBasketChanged } => "Чек уже изменён, оплачен или отменён. Обновите список отложенных чеков.",
        BasketException { Error: BasketError.BonusCardUnavailable } => "Обновите каталог и найдите бонусную карту снова.",
        BasketException { Error: BasketError.EgaisMarkInvalid } => "Проверьте код марки и обновите каталог.",
        BasketException { Error: BasketError.EgaisMarkDuplicate } => "Эта марка уже есть в чеке.",
        BasketException { Error: BasketError.TooManyEgaisMarks } => "В чеке допускается до 100 акцизных марок.",
        BasketException { Error: BasketError.EgaisQuantityBelowScanned } => "Чтобы уменьшить количество, уберите строку и отсканируйте оставшиеся бутылки.",
        BasketException { Error: BasketError.MarkingVerificationRequired } => "Отсканируйте Data Matrix товара.",
        BasketException { Error: BasketError.MarkingCodeInvalid } => "Проверьте код Data Matrix.",
        BasketException { Error: BasketError.MarkingCodeDuplicate } => "Эта марка уже есть в чеке.",
        BasketException { Error: BasketError.TooManyMarkingCodes } => "В чеке допускается до 100 кодов маркировки.",
        BasketException { Error: BasketError.MarkingQuantityFromScans } => "Уберите строку и отсканируйте каждую упаковку.",
        BasketException { Error: BasketError.MarkingGtinAmbiguous } => "Этот GTIN есть у нескольких товаров. Проверьте каталог.",
        BasketException { Error: BasketError.MarkingProductUnsupported } => "Для этой карточки сканирование марки пока недоступно.",
        _ => Describe(problem)
    };

    private const string MarkingPaymentUnavailable = "Оплата маркированного чека пока недоступна.";
    private bool CanPayMarkedCash => _fiscalDevice is IMarkingFiscalDevice && _session is { IsOffline: false };

    private static CatalogRow MakeCatalogRow(StockItem item, bool hasBalances)
    {
        var quantity = (item.QuantityMilli / 1000m).ToString("0.###", Russian);
        var text = hasBalances ? $"{item.Barcode}   ·   Остаток: {quantity} {item.UnitSymbol}".Trim(' ', '·') : item.Barcode;
        return new CatalogRow(item, text);
    }

    private sealed record CatalogRow(StockItem Item, string Text);
    private sealed record BasketRow(BasketLine Line, string Text, string Amount);
}

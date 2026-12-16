using Avalonia.Input;
using Avalonia.Interactivity;
using Grpc.Core;
using Retail.Inventory.V1;

namespace Retail.Register.Desktop;

public partial class StockWindow
{
    private readonly string? _utmConnection = Environment.GetEnvironmentVariable("RETAIL_UTM_CONNECTION")?.Trim();
    private bool _pendingEgaisPayment;
    private bool CanEditBasket => _pendingCardSale is null && !_pendingEgaisPayment;

    private async Task CompleteEgaisCheckoutAsync(RegisterSession session, StockCache cache, CancellationToken token)
    {
        if (_fiscalDevice is not IEgaisFiscalDevice device)
        {
            return;
        }
        if (cache.FindPendingEgaisReturn(session.Origin, session.User.Id) is { } pendingReturn)
        {
            var result = await Task.Run(() => session.RecoverEgaisReturnAsync(cache, device, _cardTerminal,
                submitTerminal: false, token, pendingReturn.Id), token);
            if (result?.Receipt is null && ReferenceEquals(_session, session))
            {
                BasketMessage.Text = DescribeEgaisReturn(result);
            }
            return;
        }
        if (!cache.HasPendingEgaisSale())
        {
            return;
        }
        try
        {
            if (cache.HasPendingEgaisCancellation())
            {
                if (await session.RecoverEgaisCardRefundAsync(cache, device, _cardTerminal, token) is { } refund
                    && ReferenceEquals(_session, session))
                {
                    ShowEgaisCardRefund(refund);
                }
                else if (await session.RecoverEgaisCashCancellationAsync(cache, token) is { } cancellation
                    && ReferenceEquals(_session, session))
                {
                    ShowEgaisCancellation(cancellation);
                }
                return;
            }
            var receipt = await session.RecoverEgaisCashSaleAsync(cache, token);
            if (receipt is not null && ReferenceEquals(_session, session) && _lastPaidReceipt != receipt.Id)
            {
                _lastPaidReceipt = receipt.Id;
                if (_basket?.ReceiptId == receipt.Id)
                {
                    _basket = null;
                    ShowBasket();
                }
                BasketMessage.Text = $"Чек {ReceiptNumber(receipt.Id)} восстановлен. Сдача {FormatMoney(receipt.ChangeKopecks)}.";
            }
        }
        catch (CashPaymentException problem) when (problem.Error is CashPaymentError.EgaisPaymentPending or CashPaymentError.EgaisOutcomeUnknown
            or CashPaymentError.EgaisRejected or CashPaymentError.InsufficientBonusBalance)
        {
            if (ReferenceEquals(_session, session))
            {
                BasketMessage.Text = DescribeEgaisPayment(problem.Error);
            }
        }
    }

    private async void OnRefundEgaisCardSale(object? sender, RoutedEventArgs args)
    {
        if (_busy || _session is not { IsOffline: false } session || _cache is not { } cache
            || _fiscalDevice is not IEgaisFiscalDevice device
            || cache.FindUnfiscalizedEgaisCardSale(session.Origin, session.User.Id) is not { } receipt)
        {
            return;
        }
        if (!await ConfirmRegisterActionAsync("Вернуть оплату на карту?",
                $"Чек {ReceiptNumber(receipt.Id)}, сумма {FormatMoney(receipt.CardTotalKopecks)}. Касса проверит состояние чека перед возвратом.", "Вернуть на карту"))
        {
            return;
        }
        using var operation = TimedOperation();
        SetBusy(true);
        try
        {
            var refund = await Task.Run(() => session.RefundUnfiscalizedEgaisCardSaleAsync(cache, receipt.Id, device,
                _cardTerminal, operation.Token));
            if (ReferenceEquals(_session, session) && refund is not null)
            {
                ShowEgaisCardRefund(refund);
            }
        }
        catch (CashPaymentException problem)
        {
            BasketMessage.Text = DescribeEgaisPayment(problem.Error);
        }
        catch (Exception problem) when (IsOperationError(problem) || problem is FiscalShiftException)
        {
            BasketMessage.Text = "Не удалось подтвердить возврат. Проверьте связь с ККТ, терминалом и УТМ.";
        }
        finally
        {
            SetBusy(false);
            ShowCashQueue();
        }
    }

    private void ShowEgaisCardRefund(EgaisCardRefundOutcome refund)
    {
        if (refund is { TerminalStatus: CardPaymentStatus.Approved, Cheque.Status: EgaisSaleChequeStatus.Cancelled })
        {
            ShowEgaisCancellation(refund.Cheque);
            BasketMessage.Text = $"Возврат на карту {FormatMoney(refund.Receipt.CardTotalKopecks)} подтверждён. УТМ отменил чек.";
            return;
        }
        BasketMessage.Text = refund.TerminalStatus switch
        {
            CardPaymentStatus.Approved when refund.Cheque?.CancellationStatus is EgaisSaleChequeStatus.Unknown or EgaisSaleChequeStatus.Rejected
                => "Деньги возвращены на карту. Нужна сверка отмены чека с УТМ.",
            CardPaymentStatus.Approved => "Деньги возвращены на карту. Касса ожидает подтверждение отмены УТМ.",
            CardPaymentStatus.Declined or CardPaymentStatus.Cancelled => "Терминал не выполнил возврат. Повторите возврат после проверки терминала.",
            _ => "Результат возврата на карту уточняется."
        };
    }

    internal static string DescribeEgaisPayment(CashPaymentError error) => error switch
    {
        CashPaymentError.EgaisMissingMarks => "Отсканируйте акцизную марку каждой бутылки.",
        CashPaymentError.EgaisRejected => "Проверка ЕГАИС отклонила чек. Проверьте марки и подключение УТМ.",
        CashPaymentError.InsufficientBonusBalance => "На карте недостаточно доступных бонусов. Уменьшите сумму списания.",
        CashPaymentError.EgaisPaymentPending => "Касса уточняет результат предыдущего чека ЕГАИС.",
        CashPaymentError.EgaisOutcomeUnknown => "Результат отправки в УТМ неизвестен. Перед новой оплатой нужна сверка чека.",
        CashPaymentError.EgaisDeviceBusy => "Завершите предыдущие чеки на ККТ и повторите оплату.",
        CashPaymentError.EgaisCancellationUnavailable => "Отменить можно подписанный чек после проверки, что ККТ его ещё не выпустила.",
        _ => "Для этой оплаты нужно настроить подтверждение ЕГАИС и совместимую ККТ."
    };

    private async void OnCancelEgaisCashSale(object? sender, RoutedEventArgs args)
    {
        if (_busy || _session is not { IsOffline: false } session || _cache is not { } cache
            || _fiscalDevice is not IEgaisFiscalDevice device)
        {
            return;
        }
        if (!await ConfirmRegisterActionAsync("Отменить чек ЕГАИС?",
                "Касса проверит состояние ККТ и запросит отмену в УТМ, если чек ещё можно отменить.", "Запросить отмену"))
        {
            return;
        }
        using var operation = TimedOperation();
        SetBusy(true);
        try
        {
            var cancellation = await Task.Run(() => session.CancelEgaisCashSaleAsync(cache, device, operation.Token));
            if (ReferenceEquals(_session, session))
            {
                ShowEgaisCancellation(cancellation);
            }
        }
        catch (CashPaymentException problem)
        {
            BasketMessage.Text = DescribeEgaisPayment(problem.Error);
        }
        catch (Exception problem) when (IsOperationError(problem) || problem is FiscalShiftException)
        {
            BasketMessage.Text = "Не удалось подтвердить отмену. Проверьте состояние ККТ и УТМ.";
        }
        finally
        {
            SetBusy(false);
            ShowCashQueue();
        }
    }

    private void ShowEgaisCancellation(EgaisSaleCheque cheque)
    {
        if (cheque.Status == EgaisSaleChequeStatus.Cancelled)
        {
            if (_lastPaidReceipt?.ToString() == cheque.ReceiptId)
            {
                _lastPaidReceipt = null;
            }
            if (_basket?.ReceiptId.ToString() == cheque.ReceiptId)
            {
                _basket = null;
                ShowBasket();
            }
            var cashRecorded = Guid.TryParse(cheque.ReceiptId, out var receiptId) && _cache?.FindCashReceipt(receiptId) is { CashTotalKopecks: > 0 };
            BasketMessage.Text = cashRecorded ? "УТМ подтвердил отмену чека. Проверьте расчёт наличными."
                : "УТМ подтвердил отмену чека.";
            return;
        }
        BasketMessage.Text = cheque.CancellationStatus switch
        {
            EgaisSaleChequeStatus.Unknown => "Результат отмены в УТМ неизвестен. Нужна сверка чека.",
            EgaisSaleChequeStatus.Rejected => "УТМ отклонил отмену. Нужна сверка чека.",
            _ => "Касса ожидает подтверждение отмены УТМ."
        };
    }

    private async void OnEgaisMarkKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter)
        {
            return;
        }
        args.Handled = true;
        await ApplyEgaisMarkAsync();
    }

    private async void OnApplyEgaisMark(object? sender, RoutedEventArgs args) => await ApplyEgaisMarkAsync();

    private async Task ApplyEgaisMarkAsync()
    {
        if (_busy || !CanEditBasket || _session is not { } session || _cache is not { } cache)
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
        var code = EgaisMarkInput.Text?.Trim() ?? "";
        if (code.Length is 0 or > 256 || code.Any(char.IsControl))
        {
            BasketMessage.Text = "Проверьте код акцизной марки.";
            return;
        }

        var basket = _basket ?? new SaleBasket(cache, session.Origin, price!.Id, DateOnly.FromDateTime(DateTime.Today), warehouse.Id);
        using var operation = TimedOperation();
        SetBusy(true);
        try
        {
            var mark = await session.ScanEgaisMarkAsync(basket, code, operation.Token);
            if (mark.Status == EgaisMarkStatus.Available)
            {
                _basket = basket;
                ShowBasket(mark.ProductId);
            }
            BasketMessage.Text = mark.Status switch
            {
                EgaisMarkStatus.Available => "Марка добавлена в чек.",
                EgaisMarkStatus.OtherWarehouse => "Марка числится на другом складе.",
                EgaisMarkStatus.Reserved => "Марка зарезервирована в другом чеке.",
                EgaisMarkStatus.Sold => "Эта марка уже продана.",
                EgaisMarkStatus.WrittenOff => "Эта марка списана в ЕГАИС.",
                EgaisMarkStatus.OutOfStock => "Партия этой марки выбыла со склада.",
                EgaisMarkStatus.NeedsReview => "Остаток партии требует проверки товароведом.",
                _ => "Марка не найдена для этого товара."
            };
            EgaisMarkInput.Clear();
        }
        catch (BasketException problem)
        {
            ShowBasketError(problem);
            EgaisMarkInput.SelectAll();
        }
        catch (RpcException problem) when (problem.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded)
        {
            BasketMessage.Text = "Для проверки акцизной марки нужно подключение к серверу.";
            EgaisMarkInput.SelectAll();
        }
        catch (Exception problem) when (IsOperationError(problem))
        {
            BasketMessage.Text = problem is RpcException
                ? "Сервер отклонил проверку акцизной марки."
                : Describe(problem);
        }
        finally
        {
            SetBusy(false);
            EgaisMarkInput.Focus();
        }
    }
}

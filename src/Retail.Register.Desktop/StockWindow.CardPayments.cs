using Avalonia.Interactivity;
using Retail.Inventory.V1;

namespace Retail.Register.Desktop;

public partial class StockWindow
{
    private readonly ICardTerminal _cardTerminal;
    private CashReceipt? _pendingCardSale;

    private async void OnTakeCard(object? sender, RoutedEventArgs args)
    {
        if (_usesPoscenter || _busy || LotPreviewBlocksPayment || !CanEditBasket || _session is not { } session || _cache is not { } cache
            || _basket is not { } basket || WarehousePicker.SelectedItem is not Warehouse warehouse
            || !await EnsureLocalRegisterAccessAsync(session))
        {
            return;
        }

        if (basket.BonusCard is not null && !string.IsNullOrWhiteSpace(BonusPayment.Text)
            && (!TryReadCash(BonusPayment.Text, out var bonus) || bonus != 0))
        {
            BasketMessage.Text = "Очистите сумму оплаты бонусами перед оплатой картой.";
            return;
        }

        if (!await EnsureAgeAsync(basket, session, cache))
        {
            return;
        }
        SetBusy(true);
        using var operation = TimedOperation();
        var marked = basket.Lines.Any(line => line.Product.RequiresEgaisMark);
        try
        {
            if (marked && _fiscalDevice is IEgaisFiscalDevice device && _utmConnection is { Length: > 0 })
            {
                var result = await Task.Run(() => session.PayEgaisByCardAsync(cache, basket, warehouse.Id, device,
                    _cardTerminal, _utmConnection, operation.Token));
                DisplayEgaisCardOutcome(result, basket.ReceiptId);
            }
            else
            {
                var result = await Task.Run(() => cache.PayByCardAsync(basket, warehouse.Id, session.User, _fiscalDevice,
                    _cardTerminal, operation.Token, session));
                DisplayCardOutcome(result);
            }
        }
        catch (CashPaymentException problem)
        {
            BasketMessage.Text = problem.Error switch
            {
                CashPaymentError.AgeVerificationRequired => "Требуется новая проверка возраста. Если каталог изменился, добавьте товар заново.",
                CashPaymentError.CardPaymentPending => "Сначала завершите предыдущую оплату. Проверьте также резерв бонусов.",
                CashPaymentError.CatalogChanged => "Каталог заменён. Соберите корзину заново.",
                CashPaymentError.MarkingVerificationRequired => MarkingPaymentUnavailable,
                CashPaymentError.EgaisVerificationRequired or CashPaymentError.EgaisMissingMarks or CashPaymentError.EgaisRejected
                    or CashPaymentError.EgaisPaymentPending or CashPaymentError.EgaisOutcomeUnknown
                    or CashPaymentError.EgaisDeviceBusy or CashPaymentError.EgaisCancellationUnavailable => DescribeEgaisPayment(problem.Error),
                CashPaymentError.InvalidCardPayment => "Для оплаты картой сумма должна быть больше нуля.",
                _ => "Реквизиты чека изменились. Проверьте сохранённую оплату."
            };
        }
        catch (FiscalShiftException problem)
        {
            BasketMessage.Text = DescribeShiftError(problem);
        }
        catch (Exception problem) when (IsOperationError(problem))
        {
            BasketMessage.Text = "Не удалось получить подтверждение терминала.";
        }
        finally
        {
            SetBusy(false);
        }

        await RefreshAsync();
    }

    private async void OnCheckCardPayment(object? sender, RoutedEventArgs args)
    {
        if (_pendingCardSale?.EgaisSale is not null)
        {
            await ContinueEgaisCardPaymentAsync(EgaisCardAction.Pay);
            return;
        }
        await RefreshAsync();
    }

    private async void OnCancelCardPayment(object? sender, RoutedEventArgs args)
    {
        if (_pendingCardSale is not { } pending
            || !await ConfirmRegisterActionAsync("Отменить оплату картой?",
                $"Касса уточнит состояние операции по чеку {ReceiptNumber(pending.Id)}. Завершённая оплата не отменяется этой кнопкой.", "Запросить отмену")
            || _pendingCardSale?.Id != pending.Id)
        {
            return;
        }
        if (_pendingCardSale?.EgaisSale is not null)
        {
            await ContinueEgaisCardPaymentAsync(EgaisCardAction.Cancel);
            return;
        }
        if (_busy || _session is not { } session || _cache is not { } cache
            || !await EnsureLocalRegisterAccessAsync(session))
        {
            return;
        }

        SetBusy(true);
        using var operation = TimedOperation();
        try
        {
            var result = await Task.Run(() => cache.RecoverCardSaleAsync(session.Origin, session.User.Id,
                _cardTerminal, cancel: true, operation.Token));
            DisplayCardOutcome(result);
        }
        catch (Exception problem) when (problem is CashPaymentException || IsOperationError(problem))
        {
            BasketMessage.Text = "Терминал ещё не подтвердил отмену оплаты.";
        }
        finally
        {
            SetBusy(false);
        }
        await RefreshAsync();
    }

    private async Task ContinueEgaisCardPaymentAsync(EgaisCardAction action)
    {
        if (_busy || _session is not { IsOffline: false } session || _cache is not { } cache
            || _fiscalDevice is not IEgaisFiscalDevice device || _pendingCardSale is not { } pending)
        {
            return;
        }
        SetBusy(true);
        using var operation = TimedOperation();
        try
        {
            var result = await Task.Run(() => session.RecoverEgaisCardSaleAsync(cache, device, _cardTerminal, action, operation.Token));
            DisplayEgaisCardOutcome(result, pending.Id);
        }
        catch (CashPaymentException problem)
        {
            BasketMessage.Text = DescribeEgaisPayment(problem.Error);
        }
        catch (Exception problem) when (IsOperationError(problem) || problem is FiscalShiftException)
        {
            BasketMessage.Text = "Результат операции ещё уточняется. Проверьте терминал и состояние чека.";
        }
        finally
        {
            SetBusy(false);
        }
        await RefreshAsync();
    }

    private async Task ObserveCardPaymentAsync(RegisterSession session, StockCache cache, CancellationToken token)
    {
        try
        {
            if (_fiscalDevice is IEgaisFiscalDevice device && cache.FindPendingEgaisCardSale(session.Origin, session.User.Id) is { } marked)
            {
                var markedResult = await Task.Run(() => session.RecoverEgaisCardSaleAsync(cache, device, _cardTerminal,
                    EgaisCardAction.Check, token), token);
                if (ReferenceEquals(_session, session))
                {
                    DisplayEgaisCardOutcome(markedResult, marked.Id);
                    SetPendingCardSale(cache.FindPendingEgaisCardSale(session.Origin, session.User.Id));
                }
                return;
            }
            var result = await Task.Run(async () =>
            {
                await session.ReconcilePreviousCardPaymentsAsync(cache, _cardTerminal, token);
                return await cache.RecoverCardSaleAsync(session.Origin, session.User.Id, _cardTerminal, cancel: false, token);
            }, token);
            if (ReferenceEquals(_session, session))
            {
                DisplayCardOutcome(result);
                SetPendingCardSale(cache.FindPendingCardSale(session.Origin, session.User.Id));
            }
        }
        catch (Exception problem) when (problem is CashPaymentException || IsOperationError(problem))
        {
            if (ReferenceEquals(_session, session))
            {
                SetPendingCardSale(cache.FindPendingCardSale(session.Origin, session.User.Id)
                    ?? cache.FindPendingEgaisCardSale(session.Origin, session.User.Id));
            }
        }
    }

    private void DisplayEgaisCardOutcome(CardSaleOutcome? result, Guid receipt)
    {
        if (result is null || result.Receipt is not null)
        {
            DisplayCardOutcome(result);
            return;
        }
        if (_basket?.ReceiptId == receipt)
        {
            _basket = null;
            ShowBasket();
        }
        BasketMessage.Text = result.Status == CardPaymentStatus.Declined
            ? "Терминал отклонил оплату. УТМ подтвердил отмену чека."
            : "Терминал и УТМ подтвердили отмену.";
    }

    private void DisplayCardOutcome(CardSaleOutcome? result)
    {
        if (result?.Receipt is { } receipt)
        {
            if (_basket?.ReceiptId == receipt.Id)
            {
                _basket = null;
                ShowBasket();
            }
            _lastPaidReceipt = receipt.Id;
            BasketMessage.Text = receipt.OriginalTerminalOperationId.HasValue
                ? $"Возврат {ReceiptNumber(receipt.Id)}. На карту {FormatMoney(receipt.CardTotalKopecks)}."
                : $"Чек {ReceiptNumber(receipt.Id)}. Картой оплачено {FormatMoney(receipt.CardTotalKopecks)}.";
        }
        else if (result is not null)
        {
            if (_pendingCardSale?.OriginalTerminalOperationId is not null)
            {
                BasketMessage.Text = result.Status == CardPaymentStatus.Declined ? "Терминал отклонил возврат." : "Возврат на карту отменён.";
            }
            else
            {
                BasketMessage.Text = result.Status == CardPaymentStatus.Declined
                    ? "Терминал отклонил оплату. Можно повторить или выбрать наличные."
                    : "Оплата картой отменена.";
            }
        }
    }

    private void SetPendingCardSale(CashReceipt? receipt)
    {
        if (_pendingCardSale?.TerminalOperationId == receipt?.TerminalOperationId)
        {
            return;
        }
        _pendingCardSale = receipt;
        CheckCardPayment.IsVisible = CancelCardPayment.IsVisible = receipt is not null;
        var refund = receipt?.OriginalTerminalOperationId is not null;
        CheckCardPayment.Content = receipt?.EgaisSale is not null ? "Продолжить оплату" : refund ? "Проверить возврат" : "Проверить оплату";
        CancelCardPayment.Content = refund ? "Отменить возврат" : "Отменить оплату";
        ShowBasket();
        if (receipt is not null)
        {
            var action = refund ? "возврата" : "оплаты";
            BasketMessage.Text = $"Чек {ReceiptNumber(receipt.Id)}. Проверьте результат {action} {FormatMoney(receipt.CardTotalKopecks)} на терминале.";
        }
    }
}

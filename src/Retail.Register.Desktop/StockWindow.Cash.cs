using System.Globalization;
using Avalonia.Input;
using Avalonia.Interactivity;
using Grpc.Core;
using Microsoft.Data.Sqlite;
using Retail.Inventory.V1;

namespace Retail.Register.Desktop;

public partial class StockWindow
{
    private readonly IFiscalShiftDevice _fiscalDevice;
    private readonly bool _usesPoscenter;
    private readonly SemaphoreSlim _fiscalWork = new(1, 1);
    private Guid? _lastPaidReceipt;
    private Guid? _markedCancellationTarget;
    private string? _fiscalProblem;

    private async void OnTakeCash(object? sender, RoutedEventArgs args) => await TakeCashAsync();

    private async void OnCashReceivedKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter)
        {
            args.Handled = true;
            await TakeCashAsync();
        }
    }

    private async Task TakeCashAsync()
    {
        if (_busy || _fiscalBlocked || !CanEditBasket || _session is not { } session || _cache is not { } cache || _basket is not { } basket
            || WarehousePicker.SelectedItem is not Warehouse warehouse)
        {
            return;
        }

        if (!await EnsureLocalRegisterAccessAsync(session))
        {
            return;
        }
        if (basket.HasMarkingCodes && (!CanPayMarkedCash || basket.BonusCard is not null))
        {
            BasketMessage.Text = !CanPayMarkedCash ? MarkingPaymentUnavailable : "Для оплаты маркированного чека уберите бонусную карту.";
            return;
        }

        var bonus = 0L;
        if (basket.BonusCard is not null && !string.IsNullOrWhiteSpace(BonusPayment.Text)
            && (!TryReadCash(BonusPayment.Text, out bonus) || bonus > basket.MaximumBonusPaymentKopecks))
        {
            BasketMessage.Text = "Проверьте сумму списания. Бонусами доступно до " + FormatMoney(basket.MaximumBonusPaymentKopecks) + ".";
            return;
        }
        if (bonus > 0 && session.IsOffline)
        {
            BasketMessage.Text = "Для оплаты бонусами требуется связь с сервером.";
            return;
        }
        if (_usesPoscenter && bonus > 0)
        {
            BasketMessage.Text = "Для ККТ ПОСЦЕНТР сейчас доступна оплата наличными.";
            return;
        }
        var cashDue = basket.TotalKopecks - bonus;
        var cashInput = cashDue == 0 && bonus > 0 && string.IsNullOrWhiteSpace(CashReceived.Text) ? "0" : CashReceived.Text;
        if (!TryReadCash(cashInput, out var cash))
        {
            BasketMessage.Text = "Укажите полученную сумму в рублях и копейках.";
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
            if (_usesPoscenter)
            {
                PoscenterFiscalDevice.ValidateLines(basket.Lines);
            }
            var receipt = await Task.Run(() => marked && _fiscalDevice is IEgaisFiscalDevice egais && _utmConnection is { Length: > 0 }
                ? session.SaveEgaisCashSaleAsync(cache, basket, warehouse.Id, cash, egais, _utmConnection, operation.Token, bonus)
                : bonus > 0
                    ? session.SaveCashSaleWithBonusAsync(cache, basket, warehouse.Id, cash, bonus, _fiscalDevice, operation.Token)
                    : session.SaveCashSaleAsync(cache, basket, warehouse.Id, cash, _fiscalDevice, operation.Token));
            if (!ReferenceEquals(_session, session))
            {
                return;
            }

            _basket = null;
            _lastPaidReceipt = receipt.Id;
            ShowBasket();
            CashReceived.Clear();
            BasketMessage.Text = $"Чек {ReceiptNumber(receipt.Id)} сохранён. Сдача {FormatMoney(receipt.ChangeKopecks)}.";
            ShowCashQueue();
        }
        catch (CashPaymentException problem)
        {
            if (problem.Error == CashPaymentError.HeldBasketChanged)
            {
                ShowBasketError(new BasketException(BasketError.HeldBasketChanged));
                return;
            }

            BasketMessage.Text = problem.Error switch
            {
                CashPaymentError.AgeVerificationRequired => "Требуется новая проверка возраста. Если каталог изменился, добавьте товар заново.",
                CashPaymentError.InsufficientCash => bonus == 0 ? $"Получено меньше итога {FormatMoney(cashDue)}."
                    : $"К оплате наличными {FormatMoney(cashDue)}.",
                CashPaymentError.EmptyBasket => "Добавьте товар в корзину.",
                CashPaymentError.CatalogChanged => "Каталог заменён. Соберите корзину заново.",
                CashPaymentError.MarkingVerificationRequired => MarkingPaymentUnavailable,
                CashPaymentError.MarkingCashOnly => "Маркированный чек оплачивается наличными без бонусов.",
                CashPaymentError.MarkedReceiptCancelled => "Этот маркированный чек уже отменён.",
                CashPaymentError.EgaisVerificationRequired or CashPaymentError.EgaisMissingMarks or CashPaymentError.EgaisRejected
                    or CashPaymentError.EgaisPaymentPending or CashPaymentError.EgaisOutcomeUnknown
                    or CashPaymentError.EgaisDeviceBusy or CashPaymentError.EgaisCancellationUnavailable
                    or CashPaymentError.InsufficientBonusBalance => DescribeEgaisPayment(problem.Error),
                CashPaymentError.ReceiptConflict => "Чек уже сохранён с другими данными. Проверьте сумму.",
                CashPaymentError.InvalidBonusPayment => "Проверьте карту и сумму оплаты бонусами.",
                CashPaymentError.BonusPaymentPending => "Обновите данные кассы, чтобы снять предыдущий резерв бонусов.",
                CashPaymentError.CardPaymentPending => "Проверьте незавершённую оплату картой.",
                _ => "Для оплаты выберите склад и войдите под учётной записью кассира."
            };
            return;
        }
        catch (RpcException problem) when (marked)
        {
            BasketMessage.Text = RegisterSession.IsConnectionFailure(problem)
                ? "Связь с сервером прервана. Касса проверит состояние чека при обновлении."
                : "Сервер отклонил запрос кассы. Проверьте права сотрудника и состояние чека.";
            return;
        }
        catch (MarkingSaleRejectedException problem)
        {
            BasketMessage.Text = DescribeMarkingRejection(problem.Reason);
            return;
        }
        catch (RpcException problem) when (basket.HasMarkingCodes)
        {
            BasketMessage.Text = RegisterSession.IsConnectionFailure(problem)
                ? "Нет подтверждения проверки маркировки. Повторите оплату этого чека после восстановления связи."
                : "Сервер отклонил маркированную продажу. Проверьте остаток, цену и коды.";
            return;
        }
        catch (FiscalShiftException problem)
        {
            BasketMessage.Text = DescribeShiftError(problem);
            await ObserveFiscalShiftAsync(session, operation.Token);
            return;
        }
        catch (RpcException problem) when (bonus > 0)
        {
            BasketMessage.Text = RegisterSession.IsConnectionFailure(problem)
                ? "Сервер недоступен. Проверьте связь и обновите данные кассы."
                : "Сервер отклонил оплату бонусами. Проверьте доступный баланс карты.";
            return;
        }
        catch (PoscenterException problem)
        {
            BasketMessage.Text = problem.Message;
            return;
        }
        catch (Exception problem) when (IsOperationError(problem))
        {
            BasketMessage.Text = "Не удалось сохранить чек. Проверьте состояние кассы и повторите.";
            return;
        }
        finally
        {
            SetBusy(false);
            if (marked)
            {
                ShowCashQueue();
            }
        }

        Search.Focus();
        await CompleteFiscalSalesAsync(session, cache, operation.Token);
        await RefreshAsync();
    }

    private async void OnCancelMarkedCashSale(object? sender, RoutedEventArgs args)
    {
        if (_busy || _markedCancellationTarget is not { } target || _session is not { IsOffline: false } session
            || _cache is not { } cache || _fiscalDevice is not IMarkingFiscalDevice device)
        {
            return;
        }
        if (!await ConfirmRegisterActionAsync("Отменить маркированный чек?",
                $"Касса проверит, выпустила ли ККТ чек {ReceiptNumber(target)}, перед попыткой отмены.", "Запросить отмену")
            || _markedCancellationTarget != target)
        {
            return;
        }
        using var operation = TimedOperation();
        SetBusy(true);
        try
        {
            var result = await Task.Run(() => session.CancelMarkedCashSaleAsync(cache, target, device, operation.Token));
            if (result == MarkedFiscalCancellation.Cancelled)
            {
                if (_basket?.ReceiptId == target)
                {
                    _basket = null;
                    ShowBasket();
                }
                if (_lastPaidReceipt == target)
                {
                    _lastPaidReceipt = null;
                }
                _fiscalProblem = null;
            }
            BasketMessage.Text = result switch
            {
                MarkedFiscalCancellation.Cancelled => $"Чек {ReceiptNumber(target)} отменён. Резерв снят.",
                MarkedFiscalCancellation.Fiscalized => "ККТ уже выдала документ. Обновите журнал кассы.",
                _ => "Результат ККТ неизвестен. Чек и резерв ожидают сверки."
            };
        }
        catch (RpcException problem) when (RegisterSession.IsConnectionFailure(problem))
        {
            BasketMessage.Text = "Сервер пока не подтвердил отмену. Повторите после восстановления связи.";
        }
        catch (PoscenterException problem)
        {
            BasketMessage.Text = problem.Message;
        }
        catch (Exception problem) when (IsOperationError(problem))
        {
            BasketMessage.Text = "Не удалось подтвердить отмену маркированного чека. Проверьте состояние кассы.";
        }
        finally
        {
            SetBusy(false);
            ShowCashQueue();
        }
    }

    private async Task CompleteFiscalSalesAsync(RegisterSession session, StockCache cache, CancellationToken token)
    {
        string? failure = null;
        try
        {
            await _fiscalWork.WaitAsync(token);
            try
            {
                await CompleteEgaisCheckoutAsync(session, cache, token);
                await session.FiscalizeCashSalesAsync(cache, _fiscalDevice, token);
            }
            finally
            {
                _fiscalWork.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (FiscalShiftException problem)
        {
            failure = DescribeShiftError(problem);
        }
        catch (CashReturnException problem)
        {
            failure = DescribeCashReturn(problem);
        }
        catch (CashPaymentException problem)
        {
            failure = DescribeEgaisPayment(problem.Error);
        }
        catch (PoscenterException problem)
        {
            failure = problem.Message;
        }
        catch (Exception problem) when (IsOperationError(problem))
        {
            failure = _usesPoscenter ? "ККТ ожидает сверку чека." : "Эмулятор ККТ не подтвердил чек. Касса повторит проверку.";
        }

        if (ReferenceEquals(_session, session))
        {
            _fiscalProblem = failure;
            ShowCashQueue();
        }
    }

    private void ShowCashQueue()
    {
        if (_session is not { } session || _cache is not { } cache)
        {
            CashQueueMessage.Text = "";
            CancelEgaisButton.IsVisible = false;
            CancelMarkedButton.IsVisible = false;
            _markedCancellationTarget = null;
            RefundEgaisCardButton.IsVisible = false;
            ShowRefundPayout(null);
            ShowUnapprovedReturn(null);
            ShowPendingEgaisReturn(null);
            return;
        }

        try
        {
            var status = cache.ReadCashQueue(session.Origin, session.User.Id);
            if (_basket is { } basket && cache.IsMarkedCancellationComplete(session.Origin, session.User.Id, basket.ReceiptId))
            {
                _basket = null;
                ShowBasket();
                BasketMessage.Text = $"Чек {ReceiptNumber(basket.ReceiptId)} отменён. Резерв снят.";
            }
            var unapproved = cache.FindUnapprovedCashReturn(session.Origin, session.User.Id);
            var messages = new List<string>();
            var pendingSale = cache.HasPendingEgaisSale();
            var pendingReturn = cache.HasPendingEgaisReturn();
            var pendingEgais = pendingSale || pendingReturn;
            if (pendingEgais != _pendingEgaisPayment)
            {
                _pendingEgaisPayment = pendingEgais;
                ShowBasket();
            }
            if (pendingSale)
            {
                messages.Add("Касса проверяет незавершённый чек ЕГАИС.");
            }
            if (pendingReturn)
            {
                messages.Add("Касса проверяет незавершённый возврат ЕГАИС.");
            }
            ShowPendingEgaisReturn(pendingReturn ? cache.FindPendingEgaisReturn(session.Origin, session.User.Id) : null);
            CancelEgaisButton.IsVisible = pendingSale && _fiscalDevice is IEgaisFiscalDevice
                && cache.HasPendingEgaisCashSale(session.Origin, session.User.Id) && !cache.HasPendingEgaisCancellation();
            _markedCancellationTarget = !session.IsOffline && _fiscalDevice is IMarkingFiscalDevice
                ? cache.FindMarkedCancellationCandidate(session.Origin, session.User.Id) : null;
            CancelMarkedButton.IsVisible = _markedCancellationTarget.HasValue;
            if (_markedCancellationTarget is { } marked)
            {
                CancelMarkedButton.Content = $"Отменить маркированный чек {ReceiptNumber(marked)}";
            }
            RefundEgaisCardButton.IsVisible = pendingSale && !session.IsOffline && _fiscalDevice is IEgaisFiscalDevice
                && (_fiscalProblem is not null || cache.HasPendingEgaisCancellation())
                && cache.FindUnfiscalizedEgaisCardSale(session.Origin, session.User.Id) is not null;
            if (unapproved is not null)
            {
                messages.Add($"Возврат {ReceiptNumber(unapproved.Id)} ждёт подтверждения менеджера.");
            }
            if (status.AwaitingFiscalization > 0)
            {
                messages.Add($"Ожидают ККТ {status.AwaitingFiscalization}.");
            }
            if (status.BlockedReceipt is { } blocked)
            {
                messages.Add(status.Rejection == StatusCode.DataLoss
                    ? $"Проверка контрольной суммы чека {ReceiptNumber(blocked)} не прошла."
                    : $"Сервер отклонил чек {ReceiptNumber(blocked)} ({status.Rejection}).");
            }
            else if (status.Pending > status.AwaitingFiscalization)
            {
                messages.Add($"Ожидают отправки {status.Pending - status.AwaitingFiscalization}.");
            }
            var otherRejected = cache.CountOtherRejectedCashSales(session.Origin, session.User.Id);
            if (otherRejected > 0)
            {
                messages.Add($"Чеков других кассиров с ошибкой отправки {otherRejected}.");
            }
            if (_lastPaidReceipt is { } receipt && cache.FindFiscalConfirmation(receipt) is { } confirmation)
            {
                messages.Add($"ККТ выдала документ №{confirmation.DocumentNumber}.");
                var bonus = cache.FindCashBonusDelta(receipt);
                var paid = bonus.HasValue ? cache.FindCashReceipt(receipt) : null;
                if (paid is { BonusPaymentKopecks: > 0 })
                {
                    if (paid.OriginalReceiptId is null)
                    {
                        messages.Add($"Оплачено бонусами {FormatBonus(paid.BonusPaymentKopecks)}.");
                        var earned = bonus!.Value + paid.BonusPaymentKopecks;
                        if (earned > 0)
                        {
                            messages.Add($"Начислено бонусов {FormatBonus(earned)}.");
                        }
                    }
                    else
                    {
                        messages.Add($"Изменение баланса бонусов {FormatBonus(bonus!.Value)}.");
                    }
                }
                else if (bonus is > 0)
                {
                    messages.Add($"Начислено бонусов {FormatBonus(bonus.Value)}.");
                }
                else if (bonus is < 0)
                {
                    messages.Add($"Списано бонусов {FormatBonus(-bonus.Value)}.");
                }
            }
            if (_fiscalProblem is { } problem)
            {
                messages.Add(problem);
            }

            CashQueueMessage.Text = string.Join(" ", messages);
            ShowRefundPayout(cache.FindPendingRefundPayout(session.Origin, session.User.Id));
            ShowUnapprovedReturn(unapproved);
        }
        catch (SqliteException)
        {
            CashQueueMessage.Text = "Не удалось прочитать очередь чеков.";
        }
    }

    private static bool TryReadCash(string? text, out long kopecks)
    {
        kopecks = 0;
        if (!decimal.TryParse(text?.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var rubles) || rubles is < 0 or > long.MaxValue / 100m)
        {
            return false;
        }

        var amount = rubles * 100;
        if (amount != decimal.Truncate(amount))
        {
            return false;
        }

        kopecks = (long)amount;
        return true;
    }

    private static string ReceiptNumber(Guid id) => id.ToString("N")[^12..];
}

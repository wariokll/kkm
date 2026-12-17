using Avalonia.Interactivity;

namespace Retail.Register.Desktop;

public partial class StockWindow
{
    private FiscalShift? _openShift;
    private bool _fiscalBlocked;
    private bool _canOpenFiscalShift = true;

    private async void OnOpenShift(object? sender, RoutedEventArgs args) =>
        await RunShiftCommandAsync(async (cache, actor, token) =>
        {
            var shift = await _fiscalDevice.OpenShiftAsync(Guid.CreateVersion7(), actor, token);
            DisplayShift(shift);
            ShiftReportText.Text = "";
        });

    private async void OnReadXReport(object? sender, RoutedEventArgs args)
    {
        if (_openShift is { } shift)
        {
            await RunShiftCommandAsync(async (cache, actor, token) =>
                DisplayReport(await _fiscalDevice.ReadXReportAsync(shift.Id, actor, token)));
        }
    }

    private async void OnCloseShift(object? sender, RoutedEventArgs args)
    {
        if (_openShift is { } shift
            && await ConfirmRegisterActionAsync("Закрыть смену?", "Будет сформирован Z-отчёт. Продажи продолжатся после открытия новой смены.", "Закрыть смену")
            && _openShift?.Id == shift.Id)
        {
            await RunShiftCommandAsync(async (cache, actor, token) =>
            {
                var report = await cache.CloseCashShiftAsync(shift.Id, actor, _fiscalDevice, token);
                DisplayShift(null);
                DisplayReport(report);
            });
        }
    }

    private async void OnReadZReport(object? sender, RoutedEventArgs args) =>
        await RunShiftCommandAsync(async (cache, actor, token) =>
            DisplayReport(await _fiscalDevice.ReadLastZReportAsync(token)));

    private async Task RunShiftCommandAsync(Func<StockCache, FiscalOperator, CancellationToken, Task> action)
    {
        if (_busy || _session is not { } session || _cache is not { } cache)
        {
            return;
        }

        if (!await EnsureLocalRegisterAccessAsync(session))
        {
            return;
        }

        using var operation = TimedOperation();
        SetBusy(true);
        try
        {
            await action(cache, new FiscalOperator(Guid.Parse(session.User.Id), session.User.Login), operation.Token);
        }
        catch (FiscalShiftException problem)
        {
            ShiftReportText.Text = DescribeShiftError(problem);
        }
        catch (PoscenterException problem)
        {
            ShiftReportText.Text = problem.Message;
        }
        catch (Exception problem) when (IsOperationError(problem))
        {
            ShiftReportText.Text = "Не удалось выполнить операцию ККТ. Проверьте состояние устройства.";
        }
        finally
        {
            SetBusy(false);
        }

        await RefreshAsync();
    }

    private async Task ObserveFiscalShiftAsync(RegisterSession session, CancellationToken token)
    {
        try
        {
            var status = await _fiscalDevice.ReadStatusAsync(token);
            var movement = await _fiscalDevice.ReadLastCashMovementAsync(token);
            if (ReferenceEquals(_session, session))
            {
                _canOpenFiscalShift = status.CanOpenShift;
                _fiscalBlocked = status.Attention is not null || status.Storage.Validity == FiscalLimitState.Reached
                    || status.Storage.Capacity == FiscalLimitState.Reached;
                DisplayShift(status.OpenShift?.Shift);
                DisplayFiscalHealth(status);
                DisplayLastCashMovement(movement);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception problem) when (IsOperationError(problem))
        {
            if (ReferenceEquals(_session, session))
            {
                _fiscalBlocked = true;
                DisplayShift(null, "ККТ недоступна");
                FiscalHealthStatus.Text = "Состояние ФН недоступно.";
            }
        }
    }

    private void DisplayShift(FiscalShift? shift, string? closedStatus = null)
    {
        _openShift = shift;
        ShiftStatus.Text = shift is null ? closedStatus ?? "Смена закрыта"
            : $"Смена №{shift.Number} открыта в {shift.OpenedAt.ToLocalTime():HH:mm}";
        OpenShiftButton.IsEnabled = shift is null && closedStatus is null && _canOpenFiscalShift;
        ReadXReportButton.IsEnabled = shift is not null;
        OpenReturnButton.IsEnabled = _pendingEgaisReturn is not null || shift is not null && !_fiscalBlocked;
        UpdateDrawerControls();
        UpdateCashControls();
    }

    private void DisplayFiscalHealth(FiscalDeviceStatus status)
    {
        var messages = new List<string>();
        if (status.Attention is { } attention)
        {
            messages.Add(attention);
        }
        if (status.OpenShift is { } shift)
        {
            var deadline = shift.ClosesBy.ToLocalTime();
            messages.Add(shift.Duration switch
            {
                FiscalLimitState.Reached => $"Срок смены истёк {deadline:dd.MM HH:mm}.",
                FiscalLimitState.Approaching => $"Смену скоро нужно закрыть, до {deadline:dd.MM HH:mm}.",
                _ => $"Закрыть смену до {deadline:dd.MM HH:mm}."
            });
        }

        var expires = status.Storage.ExpiresAt.ToLocalTime();
        messages.Add(!status.Storage.HasExpiration ? "Срок ФН недоступен." : status.Storage.Validity switch
        {
            FiscalLimitState.Reached => $"Срок ФН истёк {expires:dd.MM.yyyy HH:mm}.",
            FiscalLimitState.Approaching => $"ФН скоро истечёт, действует до {expires:dd.MM.yyyy HH:mm}.",
            _ => $"ФН действует до {expires:dd.MM.yyyy HH:mm}."
        });
        var remaining = status.Storage.DocumentsRemaining;
        messages.Add(status.Storage.Capacity switch
        {
            FiscalLimitState.Reached => "Память ФН заполнена.",
            FiscalLimitState.Approaching when status.Storage.HasDocumentsRemaining => $"Память ФН почти заполнена. Осталось документов ФН {remaining}.",
            FiscalLimitState.Approaching => "Память ФН почти заполнена.",
            _ when status.Storage.HasDocumentsRemaining => $"Осталось документов ФН {remaining}.",
            _ => "Количество оставшихся документов ФН недоступно."
        });
        FiscalHealthStatus.Text = string.Join(" ", messages);
    }

    private void ResetShift()
    {
        _fiscalBlocked = _usesPoscenter;
        _pendingDrawerMovement = null;
        DrawerAmount.Clear();
        DrawerOperationText.Text = "";
        DisplayLastCashMovement(null);
        DisplayShift(null, "Чтение смены…");
        FiscalHealthStatus.Text = "";
        ShiftReportText.Text = "";
    }

    private void UpdateCashControls()
    {
        var active = !_fiscalBlocked && !LotPreviewBlocksPayment && CanEditBasket && _openShift is not null && _basket is { Lines.Count: > 0 };
        var marked = _basket?.HasMarkingCodes == true;
        CashReceived.IsEnabled = TakeCash.IsEnabled = UseExactCashButton.IsEnabled = active && (!marked || CanPayMarkedCash);
        TakeCard.IsEnabled = !_usesPoscenter && !marked && active && _basket!.TotalKopecks > 0;
        BonusPayment.IsEnabled = !_usesPoscenter && _pendingCardSale is null;
    }

    private void DisplayReport(FiscalShiftReport report)
    {
        var type = report.IsClosing ? "Z-отчёт" : "X-отчёт";
        ShiftReportText.Text = $"{type} смены №{report.Shift.Number}. Чеков {report.SaleCount}. "
            + $"Выручка {FormatMoney(report.TotalKopecks)}, НДС {FormatMoney(report.VatKopecks)}.\n"
            + $"На начало {FormatMoney(report.Drawer.OpeningKopecks)}. Внесено {FormatMoney(report.Drawer.DepositedKopecks)}. "
            + $"Изъято {FormatMoney(report.Drawer.WithdrawnKopecks)}. В кассе {FormatMoney(report.Drawer.BalanceKopecks)}.";
        if (report.Returns is { Count: > 0 } refunds)
        {
            ShiftReportText.Text += $"\nВозвратов {refunds.Count} на {FormatMoney(refunds.TotalKopecks)}, НДС {FormatMoney(refunds.VatKopecks)}.";
        }
        if (report.BonusPaidKopecks > 0 || report.BonusReturnedKopecks > 0)
        {
            ShiftReportText.Text += $"\nОплачено бонусами {FormatMoney(report.BonusPaidKopecks)}. Возвращено бонусами {FormatMoney(report.BonusReturnedKopecks)}.";
        }
        if (report.CardPaidKopecks > 0)
        {
            ShiftReportText.Text += $"\nОплачено картой {FormatMoney(report.CardPaidKopecks)}.";
        }
        if (report.CardReturnedKopecks > 0)
        {
            ShiftReportText.Text += $"\nВозвращено на карту {FormatMoney(report.CardReturnedKopecks)}.";
        }
    }

    internal static string DescribeShiftError(FiscalShiftException problem) => problem.Error switch
    {
        FiscalShiftError.NoOpenShift => "Откройте смену ККТ.",
        FiscalShiftError.AlreadyOpen => "На кассе уже есть открытая смена.",
        FiscalShiftError.DifferentShift => "Смена изменилась. Проверьте её состояние.",
        FiscalShiftError.PendingReceipts => "Завершите операции, ожидающие ответа терминала, ККТ или подтверждения выдачи денег.",
        FiscalShiftError.NoClosedShift => "На этой кассе ещё нет Z-отчёта.",
        FiscalShiftError.InvalidCashMovement => "Укажите положительную сумму в рублях и копейках.",
        FiscalShiftError.InsufficientDrawerCash => "В кассе недостаточно наличных для изъятия.",
        _ => "Операция смены уже выполнена с другими реквизитами."
    };
}

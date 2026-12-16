using Avalonia.Interactivity;
using Retail.Inventory.V1;

namespace Retail.Register.Desktop;

public partial class StockWindow
{
    private CashReceipt? _pendingPayout;
    private CashReceipt? _unapprovedReturn;
    private CashReceipt? _pendingEgaisReturn;

    private async void OnOpenReturn(object? sender, RoutedEventArgs args) => await OpenReturnAsync(null);

    private async void OnApproveSavedReturn(object? sender, RoutedEventArgs args)
    {
        if (_unapprovedReturn is { } receipt)
        {
            await OpenReturnAsync(receipt);
        }
    }

    private async Task OpenReturnAsync(CashReceipt? savedReturn)
    {
        if (_busy || _session is not { } session || _cache is not { } cache
            || (_openShift is null && savedReturn is null && _pendingEgaisReturn is null))
        {
            return;
        }

        if (!await EnsureLocalRegisterAccessAsync(session))
        {
            return;
        }

        SetBusy(true);
        CashReceipt? receipt;
        try
        {
            var window = new CashReturnWindow(cache, session, _fiscalDevice, _cardTerminal, savedReturn, _pendingEgaisReturn);
            receipt = await window.ShowDialog<CashReceipt?>(this);
        }
        finally
        {
            SetBusy(false);
        }

        if (!ReferenceEquals(_session, session))
        {
            return;
        }

        if (receipt is not null)
        {
            _lastPaidReceipt = receipt.Id;
            BasketMessage.Text = receipt.OriginalTerminalOperationId.HasValue
                ? $"Возврат {ReceiptNumber(receipt.Id)}. На карту {FormatMoney(receipt.CardTotalKopecks)}."
                : $"Возврат {ReceiptNumber(receipt.Id)} на {FormatMoney(receipt.TotalKopecks)} сохранён.";
            ShowCashQueue();
            using var operation = TimedOperation();
            await CompleteFiscalSalesAsync(session, cache, operation.Token);
        }
        await RefreshAsync();
    }

    private async void OnConfirmRefund(object? sender, RoutedEventArgs args)
    {
        if (_busy || _pendingPayout is not { } receipt || _cache is not { } cache || _session is not { } session)
        {
            return;
        }

        if (!await EnsureLocalRegisterAccessAsync(session))
        {
            return;
        }

        if (!await ConfirmRegisterActionAsync("Подтвердить выдачу наличных?",
                $"Чек {ReceiptNumber(receipt.Id)}. Подтверждайте только после выдачи {FormatMoney(receipt.CashTotalKopecks)}.", "Наличные выданы")
            || _pendingPayout?.Id != receipt.Id)
        {
            return;
        }

        try
        {
            cache.ConfirmRefundPayout(receipt.Id, session.Origin, session.User.Id);
            BasketMessage.Text = $"Выдача {FormatMoney(receipt.CashTotalKopecks)} по возврату {ReceiptNumber(receipt.Id)} подтверждена.";
            ShowCashQueue();
        }
        catch (Exception problem) when (problem is CashReturnException || IsOperationError(problem))
        {
            BasketMessage.Text = "Не удалось подтвердить выдачу наличных.";
        }
    }

    private void ShowRefundPayout(CashReceipt? receipt)
    {
        _pendingPayout = receipt;
        ConfirmRefundButton.IsVisible = receipt is not null;
        RefundPayoutText.Text = receipt is null ? ""
            : $"Выдача {FormatMoney(receipt.CashTotalKopecks)} по возврату {ReceiptNumber(receipt.Id)} ожидает подтверждения.";
    }

    private void ShowUnapprovedReturn(CashReceipt? receipt)
    {
        _unapprovedReturn = receipt;
        ApproveSavedReturnButton.IsVisible = receipt is not null;
    }

    private void ShowPendingEgaisReturn(CashReceipt? receipt)
    {
        _pendingEgaisReturn = receipt;
        OpenReturnButton.Content = receipt is null ? "Возврат" : "Завершить возврат ЕГАИС";
        OpenReturnButton.IsEnabled = receipt is not null || _openShift is not null && !_fiscalBlocked;
    }

    internal static string DescribeEgaisReturn(EgaisReturnOutcome? result) => result switch
    {
        { Status: EgaisSaleChequeStatus.Rejected } => "УТМ отклонил возврат. Проверьте марки и оформите возврат с новым подтверждением.",
        { Status: EgaisSaleChequeStatus.Unknown } => "Результат возврата в УТМ неизвестен. Для продолжения нужна сверка.",
        { TerminalStatus: CardPaymentStatus.Declined or CardPaymentStatus.Cancelled }
            => "Терминал отклонил возврат. Проверьте терминал и повторите возврат.",
        { Status: EgaisSaleChequeStatus.Signed }
            => "УТМ подтвердил возврат. Касса ожидает подтверждение терминала.",
        _ => "Касса проверяет состояние возврата в УТМ."
    };

    internal static string DescribeCashReturn(CashReturnException problem) => problem.Error switch
    {
        CashReturnError.OriginalUnavailable => "Подтверждённый исходный чек этой кассы не найден.",
        CashReturnError.ExceedsRemaining => "Количество превышает доступный остаток возврата. Найдите чек снова.",
        CashReturnError.InvalidQuantity => "Проверьте количество и точность единицы товара.",
        CashReturnError.InvalidEgaisMarks => "Для возврата просканируйте марки из исходного чека.",
        CashReturnError.InvalidMarkingCodes => "Просканируйте код «Честного знака» с каждой возвращаемой упаковки из исходного чека.",
        CashReturnError.MarkedRefundRequiresCash => "Для этого возврата нужны наличная исходная оплата и ККТ с поддержкой маркировки.",
        CashReturnError.EgaisApprovalRequired => "Маркированный возврат требует подтверждения УТМ.",
        CashReturnError.CatalogChanged => "Исходный чек относится к другой базе сервера.",
        CashReturnError.ApprovalRequired => "Подтверждение менеджера должно совпадать с данными возврата.",
        CashReturnError.CardRefundRequired => "По этому чеку требуется возврат на банковскую карту.",
        CashReturnError.CardRefundPending => "Завершите предыдущую операцию терминала и синхронизируйте возврат.",
        _ => "Возврат уже сохранён с другими данными. Проверьте журнал."
    };
}

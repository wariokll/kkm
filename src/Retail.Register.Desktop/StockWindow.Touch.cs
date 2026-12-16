using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Retail.Register.Desktop;

public partial class StockWindow
{
    private void OnRegisterTabChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (ReferenceEquals(sender, args.Source) && _session is not null
            && ReferenceEquals(RegisterTabs?.SelectedItem, RegisterCheckoutTab))
        {
            Search.Focus();
        }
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

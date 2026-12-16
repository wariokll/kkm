using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;

namespace Retail.Register.Desktop;

public partial class StockWindow
{
    private async void OnBonusCard(object? sender, RoutedEventArgs args)
    {
        if (_busy || _session is not { } session || _cache is not { } cache || _basket is not { } basket
            || !await EnsureLocalRegisterAccessAsync(session))
        {
            return;
        }

        SetBusy(true);
        try
        {
            var window = new BonusCardWindow(cache, session, basket.BonusCard);
            var choice = await window.ShowDialog<BonusCardChoice?>(this);
            if (choice is not null && ReferenceEquals(_session, session) && await EnsureLocalRegisterAccessAsync(session))
            {
                basket.SetBonusCard(choice.Card);
                BonusPayment.Clear();
                ShowBasket();
                BasketMessage.Text = choice.Card is null ? "Карта снята с чека." : "";
                Search.Focus();
            }
        }
        catch (Exception problem) when (problem is BasketException or SqliteException)
        {
            ShowBasketError(problem);
        }
        finally
        {
            SetBusy(false);
        }
    }
}

using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using Retail.Inventory.V1;

namespace Retail.Register.Desktop;

public partial class StockWindow
{
    private async void OnHoldBasket(object? sender, RoutedEventArgs args)
    {
        if (_busy || _session is not { } session || _cache is not { } cache || _basket is not { } basket
            || !await EnsureLocalRegisterAccessAsync(session))
        {
            return;
        }

        var warehouse = basket.WarehouseId ?? (WarehousePicker.SelectedItem as Warehouse)?.Id;
        if (warehouse is null)
        {
            BasketMessage.Text = "Выберите склад.";
            return;
        }

        try
        {
            cache.HoldBasket(basket, warehouse, session.User);
            _basket = null;
            ShowBasket();
            BasketMessage.Text = $"Чек {ReceiptNumber(basket.ReceiptId)} отложен.";
            Search.Focus();
        }
        catch (Exception problem) when (problem is BasketException or SqliteException)
        {
            ShowBasketError(problem);
        }
    }

    private async void OnHeldBaskets(object? sender, RoutedEventArgs args)
    {
        if (_busy || _basket is not null || _session is not { } session || _cache is not { } cache
            || !await EnsureLocalRegisterAccessAsync(session))
        {
            return;
        }

        SetBusy(true);
        try
        {
            var warehouses = WarehousePicker.ItemsSource as IEnumerable<Warehouse> ?? [];
            var dialog = new HeldBasketsWindow(cache, session, warehouses);
            var basket = await dialog.ShowDialog<SaleBasket?>(this);
            if (basket is not null && ReferenceEquals(_session, session) && await EnsureLocalRegisterAccessAsync(session))
            {
                var current = WarehousePicker.ItemsSource as IEnumerable<Warehouse>;
                var warehouse = current?.FirstOrDefault(item => item.Id == basket.WarehouseId);
                if (warehouse is null)
                {
                    BasketMessage.Text = "Склад этого чека недоступен.";
                }
                else
                {
                    _basket = basket;
                    WarehousePicker.SelectedItem = warehouse;
                    LoadPriceTypes();
                    ShowBasket();
                    BasketMessage.Text = $"Открыт чек {ReceiptNumber(basket.ReceiptId)}.";
                    Search.Focus();
                }
            }
        }
        finally
        {
            SetBusy(false);
        }

        await RefreshAsync();
    }
}

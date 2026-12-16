using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using Retail.Inventory.V1;

namespace Retail.Register.Desktop;

public partial class HeldBasketsWindow : Window
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private readonly StockCache? _cache;
    private readonly RegisterSession? _session;
    private readonly Dictionary<string, string> _warehouses = new(StringComparer.Ordinal);

    public HeldBasketsWindow() => InitializeComponent();

    internal HeldBasketsWindow(StockCache cache, RegisterSession session, IEnumerable<Warehouse> warehouses) : this()
    {
        _cache = cache;
        _session = session;
        _warehouses = warehouses.ToDictionary(item => item.Id, item => item.Name, StringComparer.Ordinal);
        LoadReceipts();
    }

    private void LoadReceipts(string? message = null)
    {
        if (_cache is not { } cache || _session is not { } session)
        {
            return;
        }

        try
        {
            var rows = cache.ListHeldBaskets(session.Origin, session.User).Select(item =>
            {
                var name = _warehouses.GetValueOrDefault(item.WarehouseId, "Склад недоступен");
                var time = item.UpdatedAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm", Russian);
                var amount = (item.TotalKopecks / 100m).ToString("N2", Russian);
                var number = item.Id.ToString("N")[^12..];
                return new HeldRow(item, $"{number} · {time} · {name}\nСтрок {item.LineCount}   {amount} ₽");
            }).ToArray();
            HeldReceiptsList.ItemsSource = rows;
            HeldReceiptsList.SelectedIndex = rows.Length == 0 ? -1 : 0;
            HeldMessage.Text = message ?? (rows.Length == 0 ? "Нет отложенных чеков." : "");
        }
        catch (Exception problem) when (problem is BasketException or SqliteException or IOException or InvalidDataException or JsonException)
        {
            HeldReceiptsList.ItemsSource = null;
            HeldMessage.Text = "Не удалось прочитать отложенные чеки.";
        }
    }

    private void OnHeldSelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        OpenHeldButton.IsEnabled = CancelHeldButton.IsEnabled = HeldReceiptsList.SelectedItem is HeldRow;
    }

    private void OnOpenHeld(object? sender, RoutedEventArgs args) => ReadSelected(cancel: false);

    private async void OnCancelHeld(object? sender, RoutedEventArgs args)
    {
        if (HeldReceiptsList.SelectedItem is HeldRow row
            && await TouchActionConfirmation.ShowAsync(this, "Отменить отложенный чек?", row.Text, "Отменить чек")
            && ReferenceEquals(HeldReceiptsList.SelectedItem, row))
        {
            ReadSelected(cancel: true);
        }
    }

    private void OnClose(object? sender, RoutedEventArgs args) => Close(null);

    private void ReadSelected(bool cancel)
    {
        if (_cache is not { } cache || _session is not { } session || HeldReceiptsList.SelectedItem is not HeldRow row)
        {
            return;
        }

        if (session.IsOffline && !session.CanWorkOffline)
        {
            Close(null);
            return;
        }

        var item = row.Summary;
        try
        {
            if (cancel)
            {
                cache.CancelHeldBasket(session.Origin, session.User, item.Id, item.Revision);
                LoadReceipts("Неоплаченный чек отменён.");
            }
            else if (_warehouses.ContainsKey(item.WarehouseId))
            {
                Close(cache.OpenHeldBasket(session.Origin, session.User, item.Id, item.Revision, DateOnly.FromDateTime(DateTime.Today)));
            }
            else
            {
                HeldMessage.Text = "Склад этого чека недоступен.";
            }
        }
        catch (BasketException)
        {
            LoadReceipts("Чек уже изменён, оплачен или отменён.");
        }
        catch (Exception problem) when (problem is SqliteException or IOException or InvalidDataException or JsonException)
        {
            HeldMessage.Text = "Не удалось выполнить операцию с отложенным чеком.";
        }
    }

    private sealed record HeldRow(HeldBasketSummary Summary, string Text);
}

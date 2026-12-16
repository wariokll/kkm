using System.Globalization;
using Avalonia.Interactivity;
using Grpc.Core;
using Retail.Inventory.V1;

namespace Retail.BackOffice.Desktop;

public partial class OfficeWindow
{
    private const string ChooseExpiryProduct = "Выберите товар на загруженном складе.";
    private CancellationTokenSource? expiryRead;

    private void InitializeStockExpiry()
    {
        ExpiryDate.SelectedDate = new DateTimeOffset(DateTime.Today);
        ShowExpiryNotice(ChooseExpiryProduct);
        ExpiryDate.SelectedDateChanged += async (_, _) => await RefreshStockExpiryAsync();
        Balances.SelectionChanged += async (_, _) =>
        {
            Lots.ItemsSource = null;
            await RefreshStockExpiryAsync();
        };
        Closed += (_, _) => CancelStockExpiry();
    }

    private void CancelStockExpiry()
    {
        var previous = expiryRead;
        expiryRead = null;
        previous?.Cancel();
    }

    private void ShowExpiryNotice(string message)
    {
        ExpiryValues.IsVisible = false;
        ExpiryEgaisGroup.IsVisible = false;
        ExpiryNotExpired.Text = ExpiryExpired.Text = ExpiryUndated.Text = ExpiryEgaisHeld.Text = "";
        ExpiryNotice.Text = message;
        ExpiryNotice.IsVisible = true;
    }

    private async void ReloadStockExpiry(object? sender, RoutedEventArgs e) => await RefreshStockExpiryAsync();

    private async Task RefreshStockExpiryAsync()
    {
        CancelStockExpiry();
        if (session is not { } client || Warehouse.SelectedItem is not Choice<string> warehouse
            || Balances.SelectedItem is not Choice<StockItem> row)
        {
            ExpiryProduct.Text = "";
            ExpiryProduct.IsVisible = RefreshExpiry.IsEnabled = false;
            ShowExpiryNotice(ChooseExpiryProduct);
            return;
        }

        ExpiryProduct.Text = row.Value.Name;
        ExpiryProduct.IsVisible = true;
        RefreshExpiry.IsEnabled = ExpiryDate.SelectedDate.HasValue;
        if (ExpiryDate.SelectedDate is not { } date)
        {
            ShowExpiryNotice("Укажите дату для сравнения сроков.");
            return;
        }

        ShowExpiryNotice("Загружается свободный остаток…");
        using var request = new CancellationTokenSource();
        expiryRead = request;
        bool IsCurrent() => ReferenceEquals(expiryRead, request) && ReferenceEquals(session, client);
        try
        {
            var reply = await client.StockExpiryAsync(warehouse.Value, row.Value.ProductId,
                DateOnly.FromDateTime(date.Date), request.Token);
            if (!IsCurrent()) return;

            ExpiryNotExpired.Text = FormatExpiryQuantity(reply.DatedNotExpiredQuantityMilli, row.Value.UnitSymbol);
            ExpiryExpired.Text = FormatExpiryQuantity(reply.ExpiredQuantityMilli, row.Value.UnitSymbol);
            ExpiryUndated.Text = FormatExpiryQuantity(reply.UndatedQuantityMilli, row.Value.UnitSymbol);
            ExpiryEgaisGroup.IsVisible = reply.EgaisSourceLineHeldQuantityMilli > 0;
            ExpiryEgaisHeld.Text = ExpiryEgaisGroup.IsVisible
                ? FormatExpiryQuantity(reply.EgaisSourceLineHeldQuantityMilli, row.Value.UnitSymbol) : "";
            ExpiryNotice.IsVisible = false;
            ExpiryValues.IsVisible = true;
        }
        catch (RpcException error)
        {
            if (!IsCurrent()) return;
            ShowExpiryNotice(error.StatusCode switch
            {
                StatusCode.Unimplemented => "Этот сервер не поддерживает расчёт свободного остатка. Учётные партии доступны слева.",
                StatusCode.Unauthenticated => "Сеанс завершён или изменились права. Войдите заново.",
                StatusCode.PermissionDenied => "Расчёт свободного остатка недоступен для этой роли.",
                StatusCode.NotFound => "Склад или товар не найден. Обновите список остатков.",
                _ => "Не удалось получить свободный остаток. Нажмите «Обновить» для повтора."
            });
        }
        catch (Exception error) when (error is OperationCanceledException or InvalidDataException or ObjectDisposedException)
        {
            if (IsCurrent()) ShowExpiryNotice("Не удалось получить свободный остаток. Нажмите «Обновить» для повтора.");
        }
        finally
        {
            if (ReferenceEquals(expiryRead, request)) expiryRead = null;
        }
    }

    private static string FormatExpiryQuantity(long milli, string unit) =>
        (milli / 1000m).ToString("0.###", CultureInfo.GetCultureInfo("ru-RU")) + (unit.Length == 0 ? "" : " " + unit);
}

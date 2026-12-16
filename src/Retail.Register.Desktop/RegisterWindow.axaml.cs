using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;

namespace Retail.Register.Desktop;

public partial class RegisterWindow : Window
{
    private static readonly CultureInfo ReceiptCulture = CultureInfo.GetCultureInfo("ru-RU");
    private Checkout? _checkout;

    public RegisterWindow()
    {
        InitializeComponent();
        Opened += OnOpened;
    }

    private async void OnOpened(object? sender, EventArgs args)
    {
        try
        {
            _checkout = await Task.Run(() =>
            {
                var location = Environment.GetEnvironmentVariable("RETAIL_REGISTER_DATA")
                    ?? Path.Combine(".local", "register");
                var dataDirectory = Directory.CreateDirectory(location).FullName;
                var catalog = new DemoCatalog(Path.Combine(dataDirectory, "catalog.db"));
                catalog.Initialize();
                return new Checkout(catalog, new FileReceiptPrinter(Path.Combine(dataDirectory, "receipts")));
            });

            Status.Text = "Отсканируйте товар или нажмите «Ввести», затем «Оформить чек».";
            Barcode.IsEnabled = Sell.IsEnabled = true;
            Barcode.Focus();
        }
        catch (Exception problem) when (problem is SqliteException or IOException or UnauthorizedAccessException)
        {
            Status.Text = $"Ошибка подготовки каталога\n{problem.Message}";
        }
    }

    private async void OnBarcodeKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter)
        {
            args.Handled = true;
            await SellAsync();
        }
    }

    private async void OnSellClick(object? sender, RoutedEventArgs args) => await SellAsync();

    private async Task SellAsync()
    {
        if (_checkout is not { } checkout || !Sell.IsEnabled || string.IsNullOrWhiteSpace(Barcode.Text))
        {
            return;
        }

        var barcode = Barcode.Text;
        Barcode.IsEnabled = Sell.IsEnabled = false;
        Status.Text = "Оформление чека…";
        try
        {
            var receipt = await Task.Run(() => checkout.SellAsync(barcode));
            Status.Text = receipt is null
                ? $"Товар со штрихкодом {barcode.Trim()} отсутствует в каталоге."
                : $"{receipt.Product.Name} · {(receipt.Product.PriceKopecks / 100m).ToString("C", ReceiptCulture)}\n"
                    + $"Демонстрационный чек {receipt.Id}";
            Barcode.Clear();
        }
        catch (Exception problem) when (problem is SqliteException or IOException or UnauthorizedAccessException)
        {
            Status.Text = $"Ошибка оформления чека\n{problem.Message}";
        }
        finally
        {
            Barcode.IsEnabled = Sell.IsEnabled = true;
            Barcode.Focus();
        }
    }
}

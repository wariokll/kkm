using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using Retail.Access.V1;

namespace Retail.Register.Desktop;

public partial class AgeVerificationWindow : Window
{
    private readonly SaleBasket? _basket;
    private readonly User? _cashier;
    private readonly IMaxAgeProvider? _provider;
    private readonly CancellationTokenSource _lifetime = new();

    public AgeVerificationWindow()
    {
        InitializeComponent();
        Closed += (_, _) =>
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
            Scan.Clear();
        };
    }

    internal AgeVerificationWindow(SaleBasket basket, User cashier, IMaxAgeProvider? provider, AgeDecision? last) : this()
    {
        _basket = basket;
        _cashier = cashier;
        _provider = provider;
        MaxPanel.IsVisible = provider is not null;
        DocumentPanel.IsVisible = last != AgeDecision.Invalid;
        Status.Text = provider switch
        {
            MaxAgeEmulator => "Тестовый режим MAX. Используйте только тестовый код или проверьте документ.",
            null when last == AgeDecision.Invalid => "Повторная проверка MAX недоступна. Уберите товары 18+ или отмените чек.",
            null => "MAX не подключён. Проверьте возраст по документу. Не вводите личные данные.",
            _ => "Отсканируйте код MAX или проверьте возраст по документу."
        };
        Opened += (_, _) => { if (provider is not null) Scan.Focus(); };
    }

    private async void OnCheckMax(object? sender, RoutedEventArgs args) => await CheckMaxAsync();

    private async void OnScanKey(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter)
        {
            args.Handled = true;
            await CheckMaxAsync();
        }
    }

    private async Task CheckMaxAsync()
    {
        if (!Form.IsEnabled || _provider is null || _basket is null || _cashier is null)
        {
            return;
        }
        var scan = Scan.Text ?? "";
        Scan.Clear();
        Form.IsEnabled = false;
        DocumentSeen.IsChecked = false;
        Status.Text = "Проверка возраста…";
        var token = _lifetime.Token;
        try
        {
            var result = await _basket.CheckMaxAgeAsync(_cashier, _provider, scan, token);
            if (result.Decision is AgeDecision.Adult or AgeDecision.Denied)
            {
                Close(result.Decision == AgeDecision.Adult);
                return;
            }
            DocumentPanel.IsVisible = result.Decision == AgeDecision.Unavailable;
            Status.Text = result.Decision == AgeDecision.Unavailable
                ? "MAX не отвечает. Проверьте документ или отмените оплату."
                : "Код не принят. Повторите сканирование или вернитесь в корзину.";
            Form.IsEnabled = true;
            Scan.Focus();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception problem) when (problem is SqliteException or IOException or CashPaymentException)
        {
            Close(false);
        }
    }

    private void OnAdult(object? sender, RoutedEventArgs args)
    {
        if (DocumentSeen.IsChecked == true) RecordDocument(true);
    }

    private void OnDenied(object? sender, RoutedEventArgs args) => RecordDocument(false);

    private void RecordDocument(bool adult)
    {
        if (!Form.IsEnabled || !DocumentPanel.IsVisible || _basket is null || _cashier is null) return;
        try
        {
            Close(_basket.CheckAgeDocument(_cashier, adult).Decision == AgeDecision.Adult);
        }
        catch (Exception problem) when (problem is SqliteException or IOException or CashPaymentException)
        {
            Close(false);
        }
    }

    private void OnCancel(object? sender, RoutedEventArgs args) => Close(false);
}

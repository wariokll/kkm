using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Grpc.Core;
using Microsoft.Data.Sqlite;
using Retail.Inventory.V1;

namespace Retail.Register.Desktop;

internal sealed record BonusCardChoice(BonusCard? Card);

public partial class BonusCardWindow : Window
{
    private readonly StockCache? _cache;
    private readonly RegisterSession? _session;
    private BonusCard? _found;
    private bool _searching;

    public BonusCardWindow() => InitializeComponent();

    internal BonusCardWindow(StockCache cache, RegisterSession session, BasketBonusCard? attached) : this()
    {
        _cache = cache;
        _session = session;
        RemoveCardButton.IsVisible = attached is not null;
        CardMessage.Text = attached is null ? "" : $"К чеку применена карта покупателя {attached.CustomerName}.";
        Opened += (_, _) => CardCode.Focus();
    }

    private async void OnFindCard(object? sender, RoutedEventArgs args) => await FindAsync();

    private async void OnCodeKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter)
        {
            args.Handled = true;
            await FindAsync();
        }
    }

    private void OnCodeChanged(object? sender, TextChangedEventArgs args)
    {
        _found = null;
        ApplyCardButton.IsEnabled = false;
        CardMessage.Text = "";
    }

    private async Task FindAsync()
    {
        if (_searching || _cache is not { } cache || _session is not { } session)
        {
            return;
        }

        _searching = true;
        _found = null;
        ApplyCardButton.IsEnabled = FindCardButton.IsEnabled = CardCode.IsEnabled = false;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            var result = await session.FindBonusCardAsync(cache, CardCode.Text ?? "", limit.Token);
            _found = result?.Card;
            CardMessage.Text = result switch
            {
                null => "Нет связи с сервером и карта ещё не сохранена на этой кассе.",
                { FromCache: true } => $"{result.Card.CustomerName}. Карта найдена в автономном режиме.",
                _ => $"{result.Card.CustomerName}. Баланс бонусов {StockWindow.FormatBonus(result.Card.BalanceKopecks)}."
                    + $" Доступно для оплаты {StockWindow.FormatBonus(result.Card.AvailableKopecks)}."
            };
        }
        catch (ArgumentException problem)
        {
            CardMessage.Text = problem.Message;
        }
        catch (RpcException problem) when (problem.StatusCode == StatusCode.NotFound)
        {
            CardMessage.Text = "Бонусная карта не найдена.";
        }
        catch (Exception problem) when (problem is RpcException or OperationCanceledException or SqliteException or IOException)
        {
            CardMessage.Text = "Не удалось получить данные бонусной карты.";
        }
        finally
        {
            FindCardButton.IsEnabled = CardCode.IsEnabled = true;
            ApplyCardButton.IsEnabled = _found is not null;
            _searching = false;
        }
    }

    private void OnApplyCard(object? sender, RoutedEventArgs args)
    {
        if (_found is { } card)
        {
            Close(new BonusCardChoice(card));
        }
    }

    private void OnRemoveCard(object? sender, RoutedEventArgs args) => Close(new BonusCardChoice(null));

    private void OnClose(object? sender, RoutedEventArgs args) => Close(null);
}

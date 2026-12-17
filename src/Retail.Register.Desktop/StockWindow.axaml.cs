using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Grpc.Core;
using Microsoft.Data.Sqlite;
using Retail.Inventory.V1;

namespace Retail.Register.Desktop;

public partial class StockWindow : Window
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _stockTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private RegisterSession? _session;
    private StockCache? _cache;
    private string? _pinDisplayName;
    private CancellationTokenSource? _refreshOperation;
    private bool _refreshAgain;
    private bool _busy;

    public StockWindow() : this(FiscalConfiguration.Read())
    {
    }

    internal StockWindow(FiscalConfiguration fiscal)
    {
        InitializeComponent();
        BasketQuantity.TextChanged += (_, _) => RefreshLotPreview();
        WarehousePicker.SelectionChanged += (_, _) => { RefreshLotPreview(); UpdateCashControls(); };
        _usesPoscenter = fiscal.UsesPoscenter;
        _fiscalDevice = fiscal.Create(RegisterDataPath());
        if (_usesPoscenter)
        {
            FiscalModeLabel.Text = "ККТ · ПОСЦЕНТР";
            TakeCard.IsVisible = false;
        }
        _cardTerminal = new CardTerminalEmulator(Path.Combine(RegisterDataPath(), "card-terminal-emulator.db"),
            declinePayments: Environment.GetEnvironmentVariable("RETAIL_TERMINAL_DECLINE") == "1");
        _stockTimer.Tick += OnStockTimer;
        SignInPanel.ReloadRequested += OnReloadPinEmployees;
        Opened += async (_, _) => await LoadPinEmployeesAsync();

        Closed += (_, _) =>
        {
            _stockTimer.Stop();
            ResetReceiptQueueView();
            _lifetime.Cancel();
            SignInPanel.ResetPin();
            _session?.Dispose();
            _session = null;
            _lifetime.Dispose();
        };
    }

    private async void OnWarehouseChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (_session is { } session && _cache is { } cache && WarehousePicker.SelectedItem is Warehouse warehouse)
        {
            try
            {
                cache.RememberSelectedWarehouse(session.Origin, warehouse.Id);
            }
            catch (SqliteException problem)
            {
                Message.Text = Describe(problem);
            }
        }

        ShowStock();
        await RefreshAsync();
    }

    private void ShowWarehouses(RegisterSession session, StockCache cache, IReadOnlyList<Warehouse> warehouses)
    {
        if (WarehousePicker.ItemsSource is IEnumerable<Warehouse> current && current.SequenceEqual(warehouses))
        {
            return;
        }

        var pinned = _basket?.WarehouseId;
        var saved = pinned ?? (WarehousePicker.SelectedItem as Warehouse)?.Id ?? cache.ReadSelectedWarehouse(session.Origin);
        WarehousePicker.ItemsSource = warehouses;
        WarehousePicker.SelectedItem = warehouses.FirstOrDefault(item => item.Id == saved)
            ?? (pinned is null ? warehouses.FirstOrDefault() : null);
    }

    private async void OnSync(object? sender, RoutedEventArgs args) => await RefreshAsync();

    private async void OnStockTimer(object? sender, EventArgs args) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        if (_busy || _session is not { } session || _cache is not { } cache)
        {
            return;
        }

        if (_refreshOperation is not null)
        {
            _refreshAgain = true;
            return;
        }

        if (!await EnsureLocalRegisterAccessAsync(session))
        {
            return;
        }

        using var operation = TimedOperation();
        _refreshOperation = operation;
        var warehouse = WarehousePicker.SelectedItem as Warehouse;
        Message.Text = session.IsOffline ? OfflineStatus(cache, session, warehouse) : "Обновление каталога и остатков…";
        try
        {
            await ObserveCardPaymentAsync(session, cache, operation.Token);
            await CompleteFiscalSalesAsync(session, cache, operation.Token);
            await ObserveFiscalShiftAsync(session, operation.Token);
            if (!ReferenceEquals(_session, session))
            {
                return;
            }

            var wasOffline = session.IsOffline;
            await session.RefreshUserAsync(operation.Token);
            if (!ReferenceEquals(_session, session))
            {
                return;
            }

            if (!session.User.Roles.Contains("cashier"))
            {
                await RejectRegisterAccessAsync(session, cache, "Для входа в кассу нужна роль кассира.");
                return;
            }

            if (wasOffline)
            {
                var warehouses = await session.ListWarehousesAsync(operation.Token);
                if (!ReferenceEquals(_session, session))
                {
                    return;
                }

                cache.RememberRegisterWarehouses(session.Origin, warehouses);
                ShowWarehouses(session, cache, warehouses);
                warehouse = WarehousePicker.SelectedItem as Warehouse;
            }

            ShowSignedInUser(session);
            await session.FlushCashSalesAsync(cache, operation.Token);
            if (warehouse is not null)
            {
                await session.SyncAsync(cache, warehouse.Id, operation.Token);
            }

            await session.SyncCatalogAsync(cache, operation.Token);
            if (!ReferenceEquals(_session, session))
            {
                return;
            }

            var lastSync = warehouse is null ? null : cache.LastSync(session.Origin, warehouse.Id)?.ToLocalTime();
            Message.Text = lastSync is null ? "Каталог обновлён. На сервере пока нет складов."
                : $"Каталог и остатки обновлены {lastSync:dd.MM.yyyy HH:mm:ss}.";
        }
        catch (RpcException problem) when (problem.StatusCode is StatusCode.Unauthenticated or StatusCode.PermissionDenied)
        {
            if (ReferenceEquals(_session, session))
            {
                await RejectRegisterAccessAsync(session, cache, "Сервер отклонил сеанс кассы. Войдите снова.");
            }
        }
        catch (RpcException problem) when (RegisterSession.IsConnectionFailure(problem))
        {
            if (ReferenceEquals(_session, session))
            {
                session.MarkOffline();
                if (await EnsureLocalRegisterAccessAsync(session))
                {
                    ShowSignedInUser(session);
                    Message.Text = OfflineStatus(cache, session, warehouse);
                }
            }
        }
        catch (SynchronizationIntegrityException)
        {
            if (ReferenceEquals(_session, session))
            {
                var lastSync = warehouse is null ? null : cache.LastSync(session.Origin, warehouse.Id)?.ToLocalTime();
                Message.Text = lastSync is null ? "Касса не смогла проверить ответ сервера."
                    : $"Касса не смогла проверить ответ сервера. Последнее полное обновление {lastSync:dd.MM.yyyy HH:mm:ss}.";
            }
        }
        catch (Exception problem) when (IsOperationError(problem))
        {
            if (ReferenceEquals(_session, session))
            {
                var lastSync = warehouse is null ? null : cache.LastSync(session.Origin, warehouse.Id)?.ToLocalTime();
                Message.Text = lastSync is null ? "Обновление каталога и остатков не завершилось."
                    : $"Обновление не завершилось. Последнее полное обновление {lastSync:dd.MM.yyyy HH:mm:ss}.";
            }
        }
        finally
        {
            if (ReferenceEquals(_refreshOperation, operation))
            {
                _refreshOperation = null;
            }
        }

        if (!ReferenceEquals(_session, session))
        {
            return;
        }

        ShowCashQueue();
        LoadPriceTypes();
        ShowStock();
        if (_refreshAgain)
        {
            _refreshAgain = false;
            await RefreshAsync();
        }
    }

    private static string OfflineStatus(StockCache cache, RegisterSession session, Warehouse? warehouse)
    {
        var lastSync = warehouse is null ? null : cache.LastSync(session.Origin, warehouse.Id)?.ToLocalTime();
        return lastSync is null ? "Автономный режим. Для выбранного склада нет сохранённых остатков."
            : $"Автономный режим. Остатки от {lastSync:dd.MM.yyyy HH:mm:ss}.";
    }

    private async Task<bool> EnsureLocalRegisterAccessAsync(RegisterSession session)
    {
        if (!session.IsOffline || session.CanWorkOffline)
        {
            return true;
        }

        await SignOutAsync();
        Message.Text = "Срок автономного доступа истёк. Подключите кассу к серверу и войдите по PIN.";
        return false;
    }

    private async Task RejectRegisterAccessAsync(RegisterSession session, StockCache cache, string message)
    {
        try
        {
            cache.ForgetRegisterAccess(session.Origin, session.User.Login);
        }
        catch (SqliteException)
        {
            message += " Не удалось очистить сохранённый доступ.";
        }

        await SignOutAsync();
        Message.Text = message;
    }

    private void OnSearchChanged(object? sender, TextChangedEventArgs args) => ShowStock();

    private void ShowStock()
    {
        if (_session is not { } session || _cache is not { } cache)
        {
            return;
        }

        try
        {
            var warehouse = WarehousePicker.SelectedItem as Warehouse;
            var term = Search.Text?.Trim() ?? "";
            var hasCatalog = cache.HasCatalog(session.Origin);
            PrepareRecents(session);
            var items = hasCatalog ? cache.FindCatalogStock(session.Origin, warehouse?.Id ?? "", term)
                : warehouse is null ? [] : cache.Find(session.Origin, warehouse.Id, term);
            CatalogEmpty.IsVisible = items.Count == 0;
            CatalogEmpty.Text = term.Length == 0 ? "Каталог пока пуст. Обновите товары." : "Ничего не найдено. Проверьте код.";
            var hasBalances = warehouse is not null && (!hasCatalog || cache.HasCatalogStockSnapshot(session.Origin, warehouse.Id));
            StockResults.ItemsSource = items.Select(item => MakeCatalogRow(item, hasBalances)).ToArray();
        }
        catch (SqliteException problem)
        {
            Message.Text = Describe(problem);
        }
    }

    private void ShowSignedInUser(RegisterSession session) =>
        SignedInUser.Text = _pinDisplayName ?? (session.User.Roles.Contains("cashier") ? "Кассир" : "");

    private async void OnSignOut(object? sender, RoutedEventArgs args) => await SignOutAsync();

    private async Task SignOutAsync()
    {
        _stockTimer.Stop();
        _refreshOperation?.Cancel();
        _refreshOperation = null;
        _refreshAgain = false;
        var previous = _session;
        _session = null;
        ResetReceiptQueueView();
        RegisterTabs.SelectedItem = RegisterCheckoutTab;
        ResetShift();
        StockResults.ItemsSource = null;
        ResetBasket();
        WarehousePicker.ItemsSource = null;
        Search.Clear();
        _pinDisplayName = null;
        SignInPanel.SetEmployees([]);
        StockPanel.IsVisible = false;
        SignInPanel.IsVisible = true;
        Message.Text = "";
        if (previous is null)
        {
            return;
        }

        using var operation = TimedOperation(seconds: 3);
        try
        {
            await previous.SignOutPinAsync(operation.Token);
        }
        catch (Exception problem) when (IsOperationError(problem))
        {
            // Local sign-out takes effect even when the connection has already closed.
        }
        finally
        {
            previous.Dispose();
        }
        await LoadPinEmployeesAsync();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        SignInPanel.IsEnabled = StockPanel.IsEnabled = !busy;
    }

    private CancellationTokenSource TimedOperation(int seconds = 30)
    {
        var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        operation.CancelAfter(TimeSpan.FromSeconds(seconds));
        return operation;
    }

    private StockCache OpenCache()
    {
        var directory = Directory.CreateDirectory(RegisterDataPath());
        return new StockCache(Path.Combine(directory.FullName, _usesPoscenter ? "stock-poscenter.db" : "stock-cache.db"), AgeRestrictedGroups());
    }

    internal static string RegisterDataPath() => Environment.GetEnvironmentVariable("RETAIL_REGISTER_DATA")
        ?? Path.Combine(".local", "register");

    private static bool IsOperationError(Exception problem) =>
        problem is RpcException or OperationCanceledException or SqliteException or IOException
            or InvalidDataException or UnauthorizedAccessException or ArgumentException;

    private static string Describe(Exception problem) => problem switch
    {
        RpcException { StatusCode: StatusCode.Unauthenticated } => "Сеанс кассира завершён. Войдите по PIN.",
        RpcException { StatusCode: StatusCode.PermissionDenied } => "У этой учётной записи нет доступа к операции.",
        RpcException or OperationCanceledException => "Не удалось выполнить операцию на сервере.",
        _ => problem.Message
    };

}

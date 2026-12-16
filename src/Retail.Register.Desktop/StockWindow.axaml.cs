using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Grpc.Core;
using Microsoft.Data.Sqlite;
using Retail.Access.V1;
using Retail.Inventory.V1;

namespace Retail.Register.Desktop;

public partial class StockWindow : Window
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _stockTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly CheckBox[] _roleOptions;
    private RegisterSession? _session;
    private StockCache? _cache;
    private User? _editedUser;
    private CancellationTokenSource? _refreshOperation;
    private bool _refreshAgain;
    private bool _busy;

    public StockWindow() : this(FiscalConfiguration.Read())
    {
    }

    internal StockWindow(FiscalConfiguration fiscal)
    {
        InitializeComponent();
        _usesPoscenter = fiscal.UsesPoscenter;
        _fiscalDevice = fiscal.Create(RegisterDataPath());
        if (_usesPoscenter)
        {
            FiscalModeLabel.Text = "ККТ · ПОСЦЕНТР";
            TakeCard.IsVisible = false;
        }
        _cardTerminal = new CardTerminalEmulator(Path.Combine(RegisterDataPath(), "card-terminal-emulator.db"),
            declinePayments: Environment.GetEnvironmentVariable("RETAIL_TERMINAL_DECLINE") == "1");
        _roleOptions = [CashierRole, ClerkRole, AccountantRole, ManagerRole, AdminRole];
        _stockTimer.Tick += OnStockTimer;
        if (Environment.GetEnvironmentVariable("RETAIL_SERVER_ADDRESS") is { Length: > 0 } address)
        {
            ServerAddress.Text = address;
        }

        Closed += (_, _) =>
        {
            _stockTimer.Stop();
            _lifetime.Cancel();
            _session?.Dispose();
            _session = null;
            _lifetime.Dispose();
        };
    }

    private async void OnSignIn(object? sender, RoutedEventArgs args) => await SignInAsync();

    private async void OnPasswordKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter)
        {
            args.Handled = true;
            await SignInAsync();
        }
    }

    private async Task SignInAsync()
    {
        if (_busy)
        {
            return;
        }

        using var operation = TimedOperation();
        RegisterSession? candidate = null;
        SetBusy(true);
        Message.Text = "Вход…";
        try
        {
            var address = ServerAddress.Text?.Trim() ?? "";
            var login = UserLogin.Text?.Trim() ?? "";
            var password = UserPassword.Text ?? "";
            var cache = _cache ??= await Task.Run(OpenCache, operation.Token);
            candidate = await Task.Run(() => RegisterSession.SignInRegisterAsync(address, login, password, cache, operation.Token),
                operation.Token);
            if (!RegisterSession.CanUseRegister(candidate.User))
            {
                await candidate.SignOutAsync(operation.Token);
                Message.Text = "Для входа в кассу нужна роль кассира или администратора.";
                return;
            }

            var warehouses = cache.ReadRegisterWarehouses(candidate.Origin);
            if (!candidate.IsOffline)
            {
                try
                {
                    warehouses = await candidate.ListWarehousesAsync(operation.Token);
                    cache.RememberRegisterWarehouses(candidate.Origin, warehouses);
                }
                catch (RpcException problem) when (RegisterSession.IsConnectionFailure(problem) && candidate.CanWorkOffline)
                {
                    candidate.MarkOffline();
                }
            }

            operation.Token.ThrowIfCancellationRequested();
            _session = candidate;
            candidate = null;
            ShowSignedInUser(_session);
            ShowWarehouses(_session, cache, warehouses);
            SignInPanel.IsVisible = false;
            StockPanel.IsVisible = true;
            RegisterTabs.SelectedItem = RegisterCheckoutTab;
            _stockTimer.Start();
            Message.Text = _session.IsOffline ? OfflineStatus(cache, _session, WarehousePicker.SelectedItem as Warehouse)
                : warehouses.Count == 0 ? "На сервере пока нет складов." : "";
            ShowCashQueue();
            LoadPriceTypes();
            ShowStock();
        }
        catch (OfflineRegisterAccessException)
        {
            Message.Text = "Автономный вход недоступен. Проверьте пароль или войдите при подключении к серверу.";
        }
        catch (Exception problem) when (IsOperationError(problem))
        {
            Message.Text = Describe(problem);
        }
        finally
        {
            candidate?.Dispose();
            UserPassword.Clear();
            SetBusy(false);
            if (_session is not null) Search.Focus();
        }

        await RefreshAsync();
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

            if (!RegisterSession.CanUseRegister(session.User))
            {
                await RejectRegisterAccessAsync(session, cache, "Для входа в кассу нужна роль кассира или администратора.");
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
        Message.Text = "Срок автономного доступа истёк. Войдите при подключении к серверу.";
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
            var items = hasCatalog
                ? cache.FindCatalogStock(session.Origin, warehouse?.Id ?? "", term)
                : warehouse is null ? [] : cache.Find(session.Origin, warehouse.Id, term);
            var hasBalances = warehouse is not null && (!hasCatalog || cache.HasCatalogStockSnapshot(session.Origin, warehouse.Id));
            StockResults.ItemsSource = items.Select(item =>
            {
                var nameAndCode = $"{item.Name}   {item.Barcode}".TrimEnd();
                var quantity = (item.QuantityMilli / 1000m).ToString("0.###", Russian);
                var text = hasBalances ? $"{nameAndCode}   Остаток: {quantity} {item.UnitSymbol}".TrimEnd() : nameAndCode;
                return new CatalogRow(item, text);
            })
                .ToArray();
        }
        catch (SqliteException problem)
        {
            Message.Text = Describe(problem);
        }
    }

    private async void OnCreateUser(object? sender, RoutedEventArgs args)
    {
        if (_session is not { IsOffline: false } session || _busy)
        {
            return;
        }

        var roles = SelectedRoles();
        if (roles.Length == 0)
        {
            Message.Text = "Выберите хотя бы одну роль.";
            return;
        }

        using var operation = TimedOperation();
        SetBusy(true);
        try
        {
            var newUser = await session.CreateUserAsync(new CreateUserRequest
            {
                Login = NewLogin.Text?.Trim() ?? "", Password = NewPassword.Text ?? "", Roles = { roles }
            }, operation.Token);
            ShowAccount(newUser);
            Message.Text = $"Создана учётная запись {newUser.Login}. Роли — {RoleNames(newUser)}.";
        }
        catch (Exception problem) when (IsOperationError(problem))
        {
            Message.Text = Describe(problem);
        }
        finally
        {
            NewPassword.Clear();
            SetBusy(false);
        }
    }

    private async void OnFindUser(object? sender, RoutedEventArgs args)
    {
        if (_session is not { IsOffline: false } session || _busy)
        {
            return;
        }

        using var operation = TimedOperation();
        SetBusy(true);
        try
        {
            var user = await session.FindUserByLoginAsync(NewLogin.Text?.Trim() ?? "", operation.Token);
            ShowAccount(user);
            Message.Text = $"Открыта учётная запись {user.Login}.";
        }
        catch (Exception problem) when (IsOperationError(problem))
        {
            Message.Text = problem is RpcException { StatusCode: StatusCode.InvalidArgument }
                ? "Проверьте логин сотрудника." : Describe(problem);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnSaveRoles(object? sender, RoutedEventArgs args)
    {
        if (_session is not { IsOffline: false } session || _editedUser is not { } user || _busy)
        {
            return;
        }

        var roles = SelectedRoles();
        if (roles.Length == 0)
        {
            Message.Text = "Выберите хотя бы одну роль.";
            return;
        }

        using var operation = TimedOperation();
        SetBusy(true);
        try
        {
            var saved = await session.SetUserRolesAsync(new SetUserRolesRequest
            {
                UserId = user.Id, Roles = { roles }, ExpectedRoles = { user.Roles }
            }, operation.Token);
            ShowAccount(saved);
            ShowSignedInUser(session);
            if (!RegisterSession.CanUseRegister(session.User) && _cache is { } cache)
            {
                await RejectRegisterAccessAsync(session, cache, "Роли сохранены. Для входа в кассу нужна роль кассира или администратора.");
            }
            else
            {
                Message.Text = $"Роли {saved.Login} сохранены — {RoleNames(saved)}.";
            }
        }
        catch (Exception problem) when (IsOperationError(problem))
        {
            Message.Text = Describe(problem);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void OnNewAccount(object? sender, RoutedEventArgs args)
    {
        ShowAccount(null);
        Message.Text = "";
        NewLogin.Focus();
    }

    private void ShowAccount(User? user)
    {
        _editedUser = user;
        NewLogin.Text = user?.Login ?? "";
        NewLogin.IsReadOnly = user is not null;
        NewPassword.Clear();
        NewPassword.IsVisible = CreateUserButton.IsVisible = user is null;
        SaveRolesButton.IsVisible = user is not null;
        foreach (var checkBox in _roleOptions)
        {
            var role = (string)checkBox.Tag!;
            checkBox.IsChecked = user?.Roles.Contains(role) ?? role == "cashier";
        }
    }

    private string[] SelectedRoles() => _roleOptions.Where(option => option.IsChecked == true)
        .Select(option => (string)option.Tag!).ToArray();

    private void ShowSignedInUser(RegisterSession session)
    {
        var user = session.User;
        SignedInUser.Text = $"{user.Login} · {RoleNames(user)}";
        UserAdministration.IsVisible = !session.IsOffline && user.Roles.Contains("admin");
        if (!UserAdministration.IsVisible)
        {
            UserAdministration.IsExpanded = false;
            ShowAccount(null);
        }
    }

    private static string RoleNames(User user) => string.Join(", ", user.Roles.Select(RoleName));

    private async void OnSignOut(object? sender, RoutedEventArgs args) => await SignOutAsync();

    private async Task SignOutAsync()
    {
        _stockTimer.Stop();
        _refreshOperation?.Cancel();
        _refreshOperation = null;
        _refreshAgain = false;
        var previous = _session;
        _session = null;
        ResetShift();
        StockResults.ItemsSource = null;
        ResetBasket();
        WarehousePicker.ItemsSource = null;
        Search.Clear();
        ShowAccount(null);
        UserAdministration.IsExpanded = false;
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
            await previous.SignOutAsync(operation.Token);
        }
        catch (Exception problem) when (IsOperationError(problem))
        {
            // Local sign-out takes effect even when the connection has already closed.
        }
        finally
        {
            previous.Dispose();
        }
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
        RpcException { StatusCode: StatusCode.Unauthenticated } => "Проверьте логин и пароль.",
        RpcException { StatusCode: StatusCode.PermissionDenied } => "У этой учётной записи нет доступа к операции.",
        RpcException { StatusCode: StatusCode.AlreadyExists } => "Такой логин уже есть.",
        RpcException { StatusCode: StatusCode.NotFound } => "Учётная запись не найдена.",
        RpcException { StatusCode: StatusCode.Aborted } => "Роли уже изменены. Найдите сотрудника снова, чтобы загрузить текущие роли.",
        RpcException { StatusCode: StatusCode.FailedPrecondition } => "Сохраните роль хотя бы у одного администратора.",
        RpcException { StatusCode: StatusCode.InvalidArgument } => "Проверьте логин, пароль и роль. Пароль — от 12 до 128 символов.",
        RpcException or OperationCanceledException => "Не удалось выполнить операцию на сервере.",
        _ => problem.Message
    };

    private static string RoleName(string role) => role switch
    {
        "admin" => "администратор",
        "cashier" => "кассир",
        "stock_clerk" => "товаровед",
        "accountant" => "бухгалтер",
        "manager" => "менеджер",
        _ => role
    };
}

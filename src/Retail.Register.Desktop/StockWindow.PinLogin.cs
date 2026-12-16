using Avalonia.Interactivity;
using Grpc.Core;

namespace Retail.Register.Desktop;

public partial class StockWindow
{
    private async void OnSignInRequested(object? sender, RoutedEventArgs args) => await SignInAsync();
    private async void OnReloadPinEmployees(object? sender, RoutedEventArgs args) => await LoadPinEmployeesAsync();

    private async Task LoadPinEmployeesAsync()
    {
        if (_busy || _session is not null || _lifetime.IsCancellationRequested) return;
        using var operation = TimedOperation(seconds: 15);
        SetBusy(true);
        try
        {
            Message.Text = "Загружается список кассиров…";
            SignInPanel.SetEmployees([]);
            var connection = await OpenPinConnectionAsync(operation.Token);
            var employees = await connection.ListAsync(manager: false, excluding: null, operation.Token);
            SignInPanel.SetEmployees(employees);
            Message.Text = employees.Count == 0 ? "Нет сотрудников с ролью кассира и назначенным PIN." : "";
        }
        catch (Exception problem) when (IsOperationError(problem))
        {
            Message.Text = RegisterPinConnection.Describe(problem);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task<RegisterPinConnection> OpenPinConnectionAsync(CancellationToken token)
    {
        var cache = _cache ??= await Task.Run(OpenCache, token);
        var registerId = await Task.Run(cache.GetRegisterId, token);
        return RegisterPinConnection.FromSettings(registerId);
    }

    private async Task SignInAsync()
    {
        if (_busy || _session is not null || !SignInPanel.HasPin || SignInPanel.SelectedEmployee is not { } employee)
        {
            return;
        }

        using var operation = TimedOperation();
        RegisterSession? candidate = null;
        SetBusy(true);
        Message.Text = "Проверка PIN…";
        try
        {
            var connection = await OpenPinConnectionAsync(operation.Token);
            var pin = SignInPanel.TakePin();
            candidate = await connection.OpenAsync(employee.Id, pin, manager: false, operation.Token);
            if (!candidate.User.Roles.Contains("cashier"))
            {
                await candidate.SignOutPinAsync(operation.Token);
                Message.Text = "Для входа на кассу нужна роль кассира.";
                return;
            }

            var cache = _cache!;
            var warehouses = cache.ReadRegisterWarehouses(candidate.Origin);
            try
            {
                warehouses = await candidate.ListWarehousesAsync(operation.Token);
                cache.RememberRegisterWarehouses(candidate.Origin, warehouses);
            }
            catch (RpcException problem) when (RegisterSession.IsConnectionFailure(problem) && candidate.CanWorkOffline)
            {
                candidate.MarkOffline();
            }

            operation.Token.ThrowIfCancellationRequested();
            _session = candidate;
            candidate = null;
            _pinDisplayName = employee.DisplayName;
            ShowSignedInUser(_session);
            ShowWarehouses(_session, cache, warehouses);
            SignInPanel.IsVisible = false;
            StockPanel.IsVisible = true;
            RegisterTabs.SelectedItem = RegisterCheckoutTab;
            _stockTimer.Start();
            Message.Text = _session.IsOffline ? OfflineStatus(cache, _session, WarehousePicker.SelectedItem as Retail.Inventory.V1.Warehouse)
                : warehouses.Count == 0 ? "На сервере пока нет складов." : "";
            ShowCashQueue();
            LoadPriceTypes();
            ShowStock();
        }
        catch (Exception problem) when (IsOperationError(problem))
        {
            Message.Text = RegisterPinConnection.Describe(problem);
        }
        finally
        {
            if (candidate is not null)
            {
                using var logout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await candidate.SignOutPinAsync(logout.Token); }
                catch (Exception problem) when (problem is RpcException or OperationCanceledException) { }
                finally { candidate.Dispose(); }
            }
            SignInPanel.ResetPin();
            SetBusy(false);
            if (_session is not null) Search.Focus();
        }

        await RefreshAsync();
    }
}

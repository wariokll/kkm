using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Grpc.Core;

namespace Retail.Register.Desktop;

public sealed partial class ManagerPinWindow : Window
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly RegisterPinConnection? _connection;
    private readonly string? _cashier;
    private bool _busy;

    public ManagerPinWindow()
    {
        InitializeComponent();
        ManagerLoginPane.UseForManager();
        // Keep the existing selection, buffer and submit handler. Only their visual
        // placement changes so every digit and both exit paths fit a short screen.
        var form = ManagerLoginPane.FindControl<StackPanel>("LoginForm")!;
        var pad = ManagerLoginPane.FindControl<PinPad>("Pad")!;
        var submit = ManagerLoginPane.FindControl<Button>("SignIn")!;
        form.Margin = new Thickness(0);
        ManagerLoginPane.FindControl<TextBlock>("PaneTitle")!.Text = "Менеджер";
        // Keep the employee's name readable at the minimum dialog width.
        if (ManagerLoginPane.FindControl<ComboBox>("EmployeePicker")?.Parent is Grid pickerRow
            && pickerRow.Children.OfType<Button>().SingleOrDefault() is { } reload)
        {
            pickerRow.ColumnDefinitions = new ColumnDefinitions("*");
            pickerRow.RowDefinitions = new RowDefinitions("Auto,Auto");
            pickerRow.RowSpacing = 6;
            Grid.SetColumn(reload, 0);
            Grid.SetRow(reload, 1);
            reload.Content = "Обновить";
        }
        form.Children.Remove(pad);
        form.Children.Remove(submit);
        ManagerKeypadHost.Content = pad;
        ManagerSubmitHost.Content = submit;
        Opened += async (_, _) => await LoadAsync();
        Closed += (_, _) =>
        {
            _lifetime.Cancel();
            ManagerLoginPane.ResetPin();
            _lifetime.Dispose();
        };
    }

    internal ManagerPinWindow(RegisterPinConnection connection, string cashier) : this()
    {
        _connection = connection;
        _cashier = cashier;
    }

    private async void OnReload(object? sender, RoutedEventArgs args) => await LoadAsync();

    private async Task LoadAsync()
    {
        if (_connection is null || _busy) return;

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        operation.CancelAfter(TimeSpan.FromSeconds(12));
        SetBusy(true);
        try
        {
            Status.Text = "Загружается список менеджеров…";
            ManagerLoginPane.SetEmployees([]);
            var managers = await _connection.ListAsync(manager: true, excluding: _cashier, operation.Token);
            if (operation.IsCancellationRequested)
            {
                operation.Token.ThrowIfCancellationRequested();
            }
            ManagerLoginPane.SetEmployees(managers);
            Status.Text = managers.Count == 0 ? "Нет другого сотрудника с ролью менеджера и назначенным PIN." : "";
        }
        catch (Exception problem) when (problem is RpcException or OperationCanceledException or ArgumentException)
        {
            Status.Text = RegisterPinConnection.Describe(problem);
        }
        finally { SetBusy(false); }
    }

    private async void OnSignInRequested(object? sender, RoutedEventArgs args)
    {
        if (_connection is null || _busy || !ManagerLoginPane.HasPin || ManagerLoginPane.SelectedEmployee is not { } employee)
        {
            return;
        }

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        operation.CancelAfter(TimeSpan.FromSeconds(12));
        SetBusy(true);
        RegisterSession? manager = null;
        try
        {
            Status.Text = "Проверка PIN менеджера…";
            manager = await _connection.OpenAsync(employee.Id, ManagerLoginPane.TakePin(), manager: true, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if (manager.User.Id == _cashier || !manager.User.Roles.Contains("manager"))
            {
                Status.Text = "Возврат подтверждает другой сотрудник с ролью менеджера.";
                return;
            }

            var approved = manager;
            manager = null;
            Close(approved);
        }
        catch (Exception problem) when (problem is RpcException or OperationCanceledException or ArgumentException)
        {
            Status.Text = RegisterPinConnection.Describe(problem);
        }
        finally
        {
            if (manager is not null)
            {
                using var logout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await manager.SignOutPinAsync(logout.Token); }
                catch (Exception problem) when (problem is RpcException or OperationCanceledException) { }
                finally { manager.Dispose(); }
            }
            SetBusy(false);
        }
    }

    private void OnCancel(object? sender, RoutedEventArgs args) => Close(null);

    private void SetBusy(bool busy)
    {
        _busy = busy;
        ManagerLoginPane.IsEnabled = ManagerKeypadHost.IsEnabled = ManagerSubmitHost.IsEnabled = !busy;
    }
}

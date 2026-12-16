using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Retail.Register.Desktop;

public sealed partial class RegisterLoginPane : UserControl
{
    public RegisterLoginPane()
    {
        InitializeComponent();
        Pad.ValueChanged += (_, _) => UpdateSubmit();
    }

    public event EventHandler<RoutedEventArgs>? SignInRequested;
    public event EventHandler<RoutedEventArgs>? ReloadRequested;

    internal PinEmployee? SelectedEmployee => EmployeePicker.SelectedItem as PinEmployee;
    internal bool HasPin => Pad.HasValue;

    internal void SetEmployees(IReadOnlyList<PinEmployee> employees)
    {
        EmployeePicker.ItemsSource = employees;
        EmployeePicker.SelectedItem = null;
        ResetPin();
    }

    internal string TakePin()
    {
        var pin = Pad.Value;
        ResetPin();
        return pin;
    }

    internal void ResetPin() => Pad.Clear();

    internal void UseForManager()
    {
        LoginBanner.IsVisible = false;
        LoginShell.Classes.Remove("registerShell");
        LoginComposition.ColumnDefinitions = new ColumnDefinitions("*");
        Grid.SetColumn(LoginForm, 0);
        PaneTitle.Text = "Подтверждение менеджера";
        LoginHelp.Text = "Выберите менеджера и введите его PIN.";
        SignIn.Content = "Подтвердить PIN";
        EmployeePicker.PlaceholderText = "Выберите менеджера";
    }


    private void OnEmployeeChanged(object? sender, SelectionChangedEventArgs args) => ResetPin();
    private void UpdateSubmit() => SignIn.IsEnabled = HasPin && SelectedEmployee is not null;

    private void OnReload(object? sender, RoutedEventArgs args) => ReloadRequested?.Invoke(this, args);

    private void OnSubmit(object? sender, RoutedEventArgs args)
    {
        if (HasPin && SelectedEmployee is not null)
        {
            SignInRequested?.Invoke(this, args);
        }
    }
}

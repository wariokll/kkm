#if REGISTER_PIN_LIVE
using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Data.Sqlite;
using Retail.Access.V1;
using Retail.Inventory.V1;
using Retail.Register.Desktop;
using Xunit;

namespace Retail.Register.Desktop.Tests;

public sealed partial class TouchTests
{
    [Fact]
    public Task LocalPinLoginAndManagerConfirmationDoNotGrantAdministrationOrCachePin() => Run(async (data, input, token) =>
    {
        Assert.Equal("disposable-loopback", Environment.GetEnvironmentVariable("KKM_PIN_UI_LIVE"));
        var port = int.Parse(Environment.GetEnvironmentVariable("JournalPort")!, CultureInfo.InvariantCulture);
        var endpoint = new Uri($"http://127.0.0.1:{port}");
        using var settings = new FixtureSettings(("RETAIL_KKT_DRIVER", "emulator"),
            ("RETAIL_SERVER_ADDRESS", endpoint.AbsoluteUri), ("RETAIL_REGISTER_TERMINAL_KEY", null));
        using var channel = GrpcChannel.ForAddress(endpoint);
        var accounts = new Accounts.AccountsClient(channel);
        var admin = await accounts.LoginAsync(new()
        {
            Login = Environment.GetEnvironmentVariable("RetailAdmin__Login"),
            Password = Environment.GetEnvironmentVariable("RetailAdmin__Password")
        }, cancellationToken: token);
        var auth = new Metadata { { "authorization", "Bearer " + admin.Token } };
        var warehouse = new Stock.StockClient(channel);
        Assert.Empty((await warehouse.ListWarehousesAsync(new(), auth, cancellationToken: token)).Warehouses);
        var db = Path.Combine(data, "stock-cache.db");
        var register = new StockCache(db).GetRegisterId();

        const string cashierAlias = "Кассир, проверка";
        const string managerAlias = "Менеджер, проверка";
        const string cashierPin = "00921754";
        const string managerPin = "037611";
        string newId() => Guid.CreateVersion7().ToString();
        async Task<User> NewUser(string name, string[] roles, string display, string pin)
        {
            var user = await accounts.CreateUserAsync(new()
            {
                Login = name + "-" + Guid.NewGuid().ToString("N")[..10], Password = newId(),
                Roles = { roles }, SourceSystem = "ui-pin-fixture", SourceId = newId()
            }, auth, cancellationToken: token);
            await accounts.SetRegisterPinAsync(new() { UserId = user.Id, Pin = pin, DisplayName = display },
                auth, cancellationToken: token);
            return user;
        }
        // The POS account also has admin and manager roles in back office. Entering by PIN
        // must never grant the extra roles on this terminal or self-approval in this dialog.
        var cashier = await NewUser("cashier", ["admin", "cashier", "manager"], cashierAlias, cashierPin);
        var manager = await NewUser("manager", ["manager"], managerAlias, managerPin);
        var terminal = await accounts.ProvisionRegisterTerminalAsync(new() { RegisterId = register.ToString() },
            auth, cancellationToken: token);
        Environment.SetEnvironmentVariable("RETAIL_REGISTER_TERMINAL_KEY", terminal.TerminalKey);

        var window = new StockWindow { Width = 800, Height = 600 };
        window.Show();
        try
        {
            var pane = window.FindControl<RegisterLoginPane>("SignInPanel")!;
            var picker = pane.FindControl<ComboBox>("EmployeePicker")!;
            await WaitFor(() => picker.ItemCount == 1 && picker.IsEffectivelyEnabled, token);
            var choice = Assert.IsType<PinEmployee>(picker.Items[0]);
            Assert.Equal(cashierAlias, choice.DisplayName);
            Assert.Equal(cashier.Id, choice.Id);
            await SelectLiveEmployee(window, input, picker, choice, token);
            Digits(window, input, cashierPin);
            Assert.True(pane.IsVisible);
            Assert.Equal(new string('●', cashierPin.Length), Find<TextBlock>(window, "PinReadout").Text);
            Tap(window, input, "SignIn");
            await WaitFor(() => window.FindControl<Control>("StockPanel")!.IsVisible, token);
            Assert.False(pane.IsVisible);
            Assert.Equal(cashierAlias, Find<TextBlock>(window, "SignedInUser").Text);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Control>(), child => child.IsEffectivelyVisible &&
                AutomationProperties.GetAutomationId(child) is "UserAdministration" or "SaveRoles" or "CreateUser");

            // Open the production manager dialog with the same provisioned terminal and signed-in cashier.
            // Verify identity and privilege in the returned session, without performing a real refund.
            var assembly = typeof(StockWindow).Assembly;
            var connectionType = assembly.GetType("Retail.Register.Desktop.RegisterPinConnection", throwOnError: true)!;
            var connection = Activator.CreateInstance(connectionType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null, [endpoint, register, terminal.TerminalKey], CultureInfo.InvariantCulture)!;
            var approval = (ManagerPinWindow)Activator.CreateInstance(typeof(ManagerPinWindow), BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null, [connection, cashier.Id], CultureInfo.InvariantCulture)!;
            var approved = approval.ShowDialog<RegisterSession?>(window);
            var managerPane = approval.FindControl<RegisterLoginPane>("ManagerLoginPane")!;
            var managerPicker = managerPane.FindControl<ComboBox>("EmployeePicker")!;
            await WaitFor(() => managerPicker.ItemCount == 1 && managerPicker.IsEffectivelyEnabled, token);
            var managerChoice = Assert.IsType<PinEmployee>(managerPicker.Items[0]);
            Assert.Equal(manager.Id, managerChoice.Id);
            Assert.Equal(managerAlias, managerChoice.DisplayName);
            await SelectLiveEmployee(approval, input, managerPicker, managerChoice, token);
            Digits(approval, input, managerPin);
            Assert.False(approved.IsCompleted);
            Tap(approval, input, "SignIn");
            using var approvalSession = await approved.WaitAsync(token);
            Assert.NotNull(approvalSession);
            Assert.Equal(manager.Id, approvalSession.User.Id);
            Assert.Equal(new[] { "manager" }, approvalSession.User.Roles);
            await approvalSession.SignOutPinAsync(token);

            using var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
            sqlite.Open();
            using var saved = sqlite.CreateCommand();
            saved.CommandText = "SELECT COUNT(*) FROM register_offline_access;";
            Assert.Equal(0L, saved.ExecuteScalar()); // No cached offline credential is created by a PIN login.
            Tap(window, input, "SignOut");
            await WaitFor(() => pane.IsEffectivelyVisible, token);
            Assert.Equal("", TakePin(pane));
        }
        finally
        {
            window.Close();
            await accounts.LogoutAsync(new(), auth, cancellationToken: token);
        }
    });

    private static ComboBoxItem? LiveOption(Window window, ComboBox picker, PinEmployee employee)
    {
        Flush();
        return picker.ContainerFromItem(employee) is ComboBoxItem { IsEffectivelyVisible: true } item ? item :
            window.GetVisualDescendants().OfType<ComboBoxItem>().SingleOrDefault(option => option.IsEffectivelyVisible
                && (Equals(option.Content, employee) || Equals(option.DataContext, employee)));
    }

    private static async Task SelectLiveEmployee(Window window, TouchInput input, ComboBox picker, PinEmployee employee,
        CancellationToken token)
    {
        input.Tap(picker);
        using var rendered = CancellationTokenSource.CreateLinkedTokenSource(token);
        rendered.CancelAfter(TimeSpan.FromSeconds(10));
        ComboBoxItem? option = null;
        while (!picker.IsDropDownOpen || (option = LiveOption(window, picker, employee)) is null)
        {
            Flush();
            if (rendered.IsCancellationRequested)
                throw new InvalidOperationException($"Employee menu did not render (open: {picker.IsDropDownOpen}, active: {window.IsActive}).");
            await Task.Delay(20, token);
        }
        input.Tap(option);
        Assert.Equal(employee, picker.SelectedItem);
    }

    private sealed class FixtureSettings : IDisposable
    {
        private readonly (string Key, string? Value)[] _previous;
        public FixtureSettings(params (string Key, string? Value)[] settings)
        {
            _previous = settings.Select(pair => (pair.Key, Environment.GetEnvironmentVariable(pair.Key))).ToArray();
            foreach (var (key, value) in settings)
                Environment.SetEnvironmentVariable(key, value);
        }

        public void Dispose()
        {
            foreach (var (key, value) in _previous)
                Environment.SetEnvironmentVariable(key, value);
        }
    }
}
#endif

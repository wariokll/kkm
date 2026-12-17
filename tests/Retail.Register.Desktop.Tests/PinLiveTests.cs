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
        var adminEndpoint = new Uri($"http://127.0.0.1:{port}");
        var tlsPort = Environment.GetEnvironmentVariable("KKM_PIN_UI_MTLS_PORT");
        var endpoint = tlsPort is null ? adminEndpoint
            : new Uri($"https://localhost:{int.Parse(tlsPort, CultureInfo.InvariantCulture)}");
        string? TlsSetting(string name) => tlsPort is null ? null : Environment.GetEnvironmentVariable(name);
        using var settings = new FixtureSettings(("RETAIL_KKT_DRIVER", "emulator"),
            ("RETAIL_SERVER_ADDRESS", endpoint.AbsoluteUri), ("RETAIL_REGISTER_TERMINAL_KEY", null),
            ("RETAIL_REGISTER_CLIENT_CERTIFICATE_PATH", TlsSetting("RETAIL_REGISTER_CLIENT_CERTIFICATE_PATH")),
            ("RETAIL_REGISTER_CLIENT_CERTIFICATE_PASSWORD", TlsSetting("RETAIL_REGISTER_CLIENT_CERTIFICATE_PASSWORD")));
        using var channel = GrpcChannel.ForAddress(adminEndpoint);
        var accounts = new Accounts.AccountsClient(channel);
        var admin = await accounts.LoginAsync(new()
        {
            Login = Environment.GetEnvironmentVariable("RetailAdmin__Login"),
            Password = Environment.GetEnvironmentVariable("RetailAdmin__Password")
        }, cancellationToken: token);
        var auth = new Metadata { { "authorization", "Bearer " + admin.Token } };
        var warehouse = new Stock.StockClient(channel);
        Assert.Empty((await warehouse.ListWarehousesAsync(new(), auth, cancellationToken: token)).Warehouses);
        var boundId = Environment.GetEnvironmentVariable("KKM_PIN_UI_MTLS_BOUND_REGISTER_ID");
        if (Environment.GetEnvironmentVariable("KKM_PIN_UI_MTLS_BOUND_DOWNGRADE_FIXTURE") is { } downgrade)
        {
            await CheckRegisterBindingDowngradeAsync(endpoint, adminEndpoint, downgrade, token);
            await accounts.LogoutAsync(new(), auth, cancellationToken: token);
            return;
        }
        if (Environment.GetEnvironmentVariable("KKM_PIN_UI_MTLS_RETIRED_PATH") is not null)
        {
            try
            {
                var boundRegister = Guid.ParseExact(ReadFixtureSetting("KKM_PIN_UI_MTLS_BOUND_REGISTER_ID"), "D");
                var newTerminal = await accounts.ProvisionRegisterTerminalAsync(new() { RegisterId = boundRegister.ToString() },
                    auth, cancellationToken: token);
                Assert.NotEmpty(await RegisterSession.ListPinEmployeesAsync(endpoint, boundRegister, newTerminal.TerminalKey, token,
                    FixtureIdentity("RETAIL_REGISTER_CLIENT_CERTIFICATE_PATH")));
                await CheckTransportRejectedAsync("removed client certificate", endpoint, boundRegister, newTerminal.TerminalKey,
                    FixtureIdentity("KKM_PIN_UI_MTLS_RETIRED_PATH"), token);
            }
            finally
            {
                await accounts.LogoutAsync(new(), auth, cancellationToken: token);
            }
            return;
        }

        var db = Path.Combine(data, "stock-cache.db");
        var cache = new StockCache(db);
        var register = cache.GetRegisterId();
        if (boundId is not null)
        {
            // The test server boots first with a known fixture UUID. Seed only this disposable cache.
            using var fixture = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
            fixture.Open();
            using var seed = fixture.CreateCommand();
            seed.CommandText = "UPDATE cash_register SET id = $id WHERE singleton=1;";
            seed.Parameters.AddWithValue("$id", Guid.ParseExact(boundId, "D").ToString());
            Assert.Equal(1, seed.ExecuteNonQuery());
            register = cache.GetRegisterId();
        }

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
        if (tlsPort is not null) await CheckTlsEndpointAsync(endpoint, adminEndpoint, register, terminal.TerminalKey, token);
        if (boundId is not null)
        {
            var other = Guid.ParseExact(ReadFixtureSetting("KKM_PIN_UI_MTLS_SECOND_REGISTER_ID"), "D");
            var blocked = Guid.ParseExact(ReadFixtureSetting("KKM_PIN_UI_MTLS_BLOCKED_REGISTER_ID"), "D");
            var legacy = Guid.NewGuid();
            var otherTerminal = await accounts.ProvisionRegisterTerminalAsync(new() { RegisterId = other.ToString() },
                auth, cancellationToken: token);
            var legacyTerminal = await accounts.ProvisionRegisterTerminalAsync(new() { RegisterId = legacy.ToString() },
                auth, cancellationToken: token);
            var blockedTerminal = await accounts.ProvisionRegisterTerminalAsync(new() { RegisterId = blocked.ToString() },
                auth, cancellationToken: token);
            await CheckBoundPinAsync(endpoint, adminEndpoint, (register, terminal.TerminalKey), (other, otherTerminal.TerminalKey),
                (legacy, legacyTerminal.TerminalKey), (blocked, blockedTerminal.TerminalKey), (cashier.Id, cashierPin),
                (manager.Id, managerPin), token);
            await CheckIssuedRegisterSessionsAsync(endpoint, adminEndpoint, register, other, legacy,
                terminal.TerminalKey, cashier.Id, cashierPin, manager.Id, managerPin, token);
        }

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
            var connection = connectionType.GetMethod("FromSettings", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [register, endpoint.AbsoluteUri])!;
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

    private static string ReadFixtureSetting(string key) => Environment.GetEnvironmentVariable(key)
        ?? throw new InvalidOperationException($"Missing disposable TLS fixture setting {key}.");

    private static RegisterClientCertificate FixtureIdentity(string setting) =>
        new(ReadFixtureSetting(setting), ReadFixtureSetting("RETAIL_REGISTER_CLIENT_CERTIFICATE_PASSWORD"));

    private static async Task CheckTlsEndpointAsync(Uri endpoint, Uri adminEndpoint, Guid register, string key, CancellationToken token)
    {
        var identity = FixtureIdentity("RETAIL_REGISTER_CLIENT_CERTIFICATE_PATH");
        var unlisted = FixtureIdentity("KKM_PIN_UI_MTLS_UNLISTED_CERTIFICATE_PATH");
        var sameAddressWrongName = new UriBuilder(endpoint) { Host = "127.0.0.1" }.Uri;

        Assert.NotEmpty(await RegisterSession.ListPinEmployeesAsync(endpoint, register, key, token, identity));
        var invalidTerminal = await Assert.ThrowsAsync<RpcException>(() =>
            RegisterSession.ListPinEmployeesAsync(endpoint, register, new string(key[0] == '0' ? '1' : '0', 64), token, identity));
        Assert.Equal(StatusCode.Unauthenticated, invalidTerminal.StatusCode);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            RegisterSession.ListPinEmployeesAsync(adminEndpoint, register, key, token, identity));

        await CheckTransportRejectedAsync("missing client certificate", endpoint, register, key, null, token);
        await CheckTransportRejectedAsync("unlisted client certificate", endpoint, register, key, unlisted, token);
        await CheckTransportRejectedAsync("incorrect server name", sameAddressWrongName, register, key, identity, token);
    }

    private static async Task CheckTransportRejectedAsync(string scenario, Uri endpoint, Guid register, string key,
        RegisterClientCertificate? certificate, CancellationToken token)
    {
        var rejected = await Assert.ThrowsAsync<RpcException>(() =>
            RegisterSession.ListPinEmployeesAsync(endpoint, register, key, token, certificate));
        // TLS alerts can appear before or after a request is attempted by HTTP/2.
        Assert.True((rejected.StatusCode is StatusCode.Unavailable or StatusCode.Internal)
            && rejected.Status.DebugException is HttpRequestException or IOException,
            $"{scenario}: {rejected.Status}");
    }

    private static async Task CheckBoundPinAsync(Uri endpoint, Uri adminEndpoint, (Guid Register, string Key) bound,
        (Guid Register, string Key) other, (Guid Register, string Key) legacy, (Guid Register, string Key) blocked,
        (string Employee, string Pin) cashier, (string Employee, string Pin) manager, CancellationToken token)
    {
        var identity = FixtureIdentity("RETAIL_REGISTER_CLIENT_CERTIFICATE_PATH");
        var renewal = FixtureIdentity("KKM_PIN_UI_MTLS_RENEWAL_PATH");
        var second = FixtureIdentity("KKM_PIN_UI_MTLS_SECOND_PATH");

        Assert.NotEmpty(await RegisterSession.ListPinEmployeesAsync(endpoint, bound.Register, bound.Key, token, renewal));
        using var renewed = await RegisterSession.LoginWithPinAsync(endpoint, bound.Register, bound.Key, cashier.Employee, cashier.Pin, token, renewal);
        Assert.Equal(cashier.Employee, renewed.User.Id);
        await renewed.SignOutPinAsync(token);
        Assert.NotEmpty(await RegisterSession.ListPinEmployeesAsync(endpoint, other.Register, other.Key, token, second));
        using var secondSession =
            await RegisterSession.LoginManagerWithPinAsync(endpoint, other.Register, other.Key, manager.Employee, manager.Pin, token, second);
        Assert.Equal(manager.Employee, secondSession.User.Id);
        await secondSession.SignOutPinAsync(token);
        Assert.NotEmpty(await RegisterSession.ListPinEmployeesAsync(adminEndpoint, legacy.Register, legacy.Key, token));

        static async Task Rejected(Func<Task> request)
        {
            var denial = await Assert.ThrowsAsync<RpcException>(request);
            Assert.Equal(StatusCode.PermissionDenied, denial.StatusCode);
        }

        // Every call below otherwise contains a correct key (and correct PIN for logins).
        await Rejected(() => RegisterSession.ListPinEmployeesAsync(endpoint, other.Register, other.Key, token, identity));
        await Rejected(() => RegisterSession.LoginWithPinAsync(endpoint, other.Register, other.Key, cashier.Employee, cashier.Pin, token, identity));
        await Rejected(() => RegisterSession.ListPinEmployeesAsync(endpoint, bound.Register, bound.Key, token, second));
        await Rejected(() => RegisterSession.LoginManagerWithPinAsync(endpoint, bound.Register, bound.Key, manager.Employee, manager.Pin, token, second));
        await Rejected(() => RegisterSession.ListPinEmployeesAsync(endpoint, legacy.Register, legacy.Key, token, identity));
        await Rejected(() => RegisterSession.ListPinEmployeesAsync(adminEndpoint, bound.Register, bound.Key, token));
        await Rejected(() => RegisterSession.LoginWithPinAsync(adminEndpoint, bound.Register, bound.Key, cashier.Employee, cashier.Pin, token));
        await Rejected(() => RegisterSession.LoginManagerWithPinAsync(adminEndpoint, bound.Register, bound.Key, manager.Employee, manager.Pin, token));
        await Rejected(() => RegisterSession.ListPinEmployeesAsync(adminEndpoint, blocked.Register, blocked.Key, token));
        await Rejected(() => RegisterSession.LoginWithPinAsync(adminEndpoint, blocked.Register, blocked.Key, cashier.Employee, cashier.Pin, token));
        await Rejected(() => RegisterSession.ListPinEmployeesAsync(endpoint, blocked.Register, blocked.Key, token, identity));
    }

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
        using var rendered = CancellationTokenSource.CreateLinkedTokenSource(token);
        rendered.CancelAfter(TimeSpan.FromSeconds(10));
        await WaitFor(() =>
        {
            Flush();
            window.UpdateLayout();
            return window.IsActive && picker.IsEffectivelyVisible && picker.IsEffectivelyEnabled
                && picker.Bounds.Width > 0 && picker.Bounds.Height > 0;
        }, rendered.Token);
        input.Tap(picker);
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

using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Retail.Register.Desktop;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(Retail.Register.Desktop.Tests.TouchTests))]

namespace Retail.Register.Desktop.Tests;

public sealed partial class TouchTests
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<RegisterApplication>().UseHeadless(new());

    [Fact]
    public Task TestDriverRoutesSingleTouchToARealButton() => Run((_, input, _) =>
    {
        var button = new Button { Content = "Test" };
        var hits = 0;
        button.Click += (_, _) => hits++;
        var window = new Window { Width = 400, Height = 300, Content = button };
        window.Show();
        try
        {
            Flush();
            input.Tap(button);
            Assert.Equal(1, hits);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task DemoReceiptFromOnScreenDigitsOnly() => Run(async (data, input, token) =>
    {
        var window = new RegisterWindow { Width = 800, Height = 600 };
        window.Show();
        try
        {
            await WaitFor(() => Find<Button>(window, "Sell").IsEffectivelyEnabled, token);
            var pad = await OpenNumber(window, input, "Barcode", token);
            Assert.False(Visible(pad, "PinSeparator"));
            Digits(pad, input, "2000000000014");
            Tap(pad, input, "PinBackspace");
            Digits(pad, input, "5");
            Tap(pad, input, "RegisterNumber.Apply");
            await WaitFor(() => Find<TextBox>(window, "Barcode").Text == "2000000000015", token);
            Assert.Empty(Directory.GetFiles(Path.Combine(data, "receipts"), "*.json"));
            Tap(window, input, "Sell");
            await WaitFor(() => Directory.EnumerateFiles(Path.Combine(data, "receipts"), "*.json").Any(), token);
            var receipt = await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(Path.Combine(data, "receipts"), "*.json")), token);
            Assert.Contains("2000000000015", receipt);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(800, 600)]
    [InlineData(1024, 600)]
    public Task LoginPaneRequiresExplicitTouchAndKeepsLeadingZero(int width, int height) => Run((_, input, _) =>
    {
        var pane = new RegisterLoginPane();
        var window = new Window { Width = width, Height = height, Content = pane };
        var first = new PinEmployee(Guid.NewGuid().ToString(), "Анна", ["cashier"]);
        var second = new PinEmployee(Guid.NewGuid().ToString(), "Борис", ["cashier"]);
        SetEmployees(pane, first, second);
        string? value = null;
        var count = 0;
        pane.SignInRequested += (_, _) => { count++; value = TakePin(pane); };
        window.Show();
        try
        {
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBox>(), box => box.IsEffectivelyVisible);
            var picker = Find<ComboBox>(window, "RegisterEmployeePicker");
            Assert.Equal("Сотрудник", AutomationProperties.GetName(picker));
            Assert.False(Find<Button>(window, "SignIn").IsEffectivelyEnabled);
            input.Tap(picker);
            input.Tap(ComboOption(window, first));
            Assert.Equal(first, picker.SelectedItem);
            Digits(window, input, "00001267"); // Filling to typical 4/6/8 lengths does not submit.
            Assert.Equal(0, count);
            Assert.Equal(new string('●', 8), Find<TextBlock>(window, "PinReadout").Text);
            Assert.False(Visible(window, "PinSeparator"));
            Assert.Contains("Удалить", AutomationProperties.GetName(Find<Button>(window, "PinBackspace")));

            input.Tap(picker);
            input.Tap(ComboOption(window, second));
            Assert.Equal(second, picker.SelectedItem);
            Assert.False(Find<Button>(window, "SignIn").IsEffectivelyEnabled); // Switching operator clears the PIN.
            Digits(window, input, "005");
            Tap(window, input, "PinClear");
            Digits(window, input, "007");
            Tap(window, input, "PinBackspace");
            Digits(window, input, "2");
            Assert.Equal(0, count);
            Tap(window, input, "SignIn");
            Assert.Equal("002", value);
            Assert.Equal(1, count);
            Assert.False(Find<Button>(window, "SignIn").IsEffectivelyEnabled);
            Assert.DoesNotContain("002", Find<TextBlock>(window, "PinReadout").Text);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task UnpairedTerminalDoesNotOfferAnEmployeeOrAllowSignIn() => Run(async (data, input, token) =>
    {
        var window = new StockWindow { Width = 800, Height = 600 };
        window.Show();
        try
        {
            var pane = window.FindControl<RegisterLoginPane>("SignInPanel")!;
            var picker = pane.FindControl<ComboBox>("EmployeePicker")!;
            var status = window.FindControl<TextBlock>("Message")!;
            await WaitFor(() => status.Text?.Contains("не подключена", StringComparison.Ordinal) == true
                && picker.IsEffectivelyEnabled, token);
            var expectedId = new StockCache(Path.Combine(data, "stock-cache.db")).GetRegisterId();
            Assert.Contains(expectedId.ToString("D"), status.Text);
            Assert.Equal(0, picker.ItemCount);
            Digits(window, input, "012345");
            Assert.False(Find<Button>(window, "SignIn").IsEffectivelyEnabled);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task ManagerDialogRequiresSelectionAndNeverShowsPinDigits() => Run((_, input, _) =>
    {
        var window = new ManagerPinWindow { Width = 520, Height = 525 };
        var pane = window.FindControl<RegisterLoginPane>("ManagerLoginPane")!;
        var employee = new PinEmployee(Guid.NewGuid().ToString(), "Старший смены", ["manager"]);
        SetEmployees(pane, employee);
        var submitCount = 0;
        pane.SignInRequested += (_, _) => submitCount++;
        window.Show();
        try
        {
            var picker = Find<ComboBox>(window, "RegisterEmployeePicker");
            Assert.False(Find<Button>(window, "SignIn").IsEffectivelyEnabled);
            input.Tap(picker);
            input.Tap(ComboOption(window, employee));
            Digits(window, input, "03118");
            Assert.Equal(0, submitCount);
            Assert.Equal(new string('●', 5), Find<TextBlock>(window, "PinReadout").Text);
            Tap(window, input, "CloseManagerPin");
            Assert.False(window.IsVisible);
            Assert.Equal("", TakePin(pane));
        }
        finally { if (window.IsVisible) window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task RefundReceiptNumberAcceptsHexWithoutKeyboardAndDoesNotTriggerLookup() => Run(async (_, input, token) =>
    {
        var window = new CashReturnWindow { Width = 700, Height = 535 };
        window.Show();
        try
        {
            Tap(window, input, "OpenReturnReceiptPad");
            await WaitFor(() => window.OwnedWindows.Any(child => child.IsVisible), token);
            var pad = Assert.Single(window.OwnedWindows, child => child.IsVisible);
            Assert.False(Find<Button>(pad, "UseReturnReceiptNumber").IsEffectivelyEnabled);
            foreach (var character in "00A1B2C3D4EF")
                Tap(pad, input, (char.IsAsciiDigit(character) ? "Pin" : "Hex") + character);
            Assert.True(Find<Button>(pad, "UseReturnReceiptNumber").IsEffectivelyEnabled);
            var receipt = window.FindControl<TextBox>("OriginalReceipt")!;
            Assert.True(string.IsNullOrEmpty(receipt.Text));
            Tap(pad, input, "UseReturnReceiptNumber");
            await WaitFor(() => receipt.Text == "00a1b2c3d4ef", token);
            Assert.False(Find<Button>(window, "SaveReturn").IsEffectivelyEnabled);
            Tap(window, input, "CloseReturn");
            Assert.False(window.IsVisible);
        }
        finally { if (window.IsVisible) window.Close(); }
    });

    [Fact]
    public Task BonusCardAcceptsLeadingZerosAndCanStillReceiveAlphanumericScan() => Run(async (_, input, token) =>
    {
        var window = new BonusCardWindow { Width = 520 };
        window.Show();
        try
        {
            var pad = await OpenNumber(window, input, "BonusCardCode", token);
            Digits(pad, input, "00123");
            Tap(pad, input, "RegisterNumber.Apply");
            await WaitFor(() => Find<TextBox>(window, "BonusCardCode").Text == "00123", token);
            Assert.False(Find<Button>(window, "ApplyBonusCard").IsEffectivelyEnabled);
            pad = await OpenNumber(window, input, "BonusCardCode", token);
            Digits(pad, input, "4");
            Tap(pad, input, "RegisterNumber.Cancel");
            await WaitFor(() => window.OwnedWindows.All(child => !child.IsVisible), token);
            Assert.Equal("00123", Find<TextBox>(window, "BonusCardCode").Text);

            // This one event represents a keyboard-wedge scanner, not manual cashier entry.
            // TextBox remains an editable scanner target; the PIN pad is not forced open.
            var card = Find<TextBox>(window, "BonusCardCode");
            input.Tap(card);
            card.SelectAll();
            window.KeyTextInput("LOYALfixture");
            Assert.Equal("LOYALfixture", card.Text);
            Assert.DoesNotContain(window.OwnedWindows, child => child.IsVisible);
            Tap(window, input, "CloseBonusCard");
            Assert.False(window.IsVisible);
        }
        finally { if (window.IsVisible) window.Close(); }
    });

    [Theory]
    [InlineData(800, 600)]
    [InlineData(1024, 600)]
    public Task CheckoutControlsAndDecimalPadAreReachableInCompactLayout(int width, int height) => Run(async (_, input, token) =>
    {
        var window = new StockWindow { Width = width, Height = height };
        window.Show();
        try
        {
            // View geometry only. Authentication, stock and money are tested separately.
            var signIn = window.FindControl<Control>("SignInPanel")!;
            await WaitFor(() => signIn.IsEffectivelyEnabled, token);
            signIn.IsVisible = false;
            window.FindControl<Control>("StockPanel")!.IsVisible = true;
            Flush();
            foreach (var id in new[] { "AddProduct", "TakeCash", "TakeCard", "UseExactCash", "RegisterEgaisMode" })
            {
                var command = Find<Control>(window, id);
                Assert.InRange(command.Bounds.Height, 44, height);
                PointInWindow(command);
            }
            var owner = Find<TextBox>(window, "AddQuantity");
            var previous = owner.Text;
            var pad = await OpenNumber(window, input, "AddQuantity", token);
            Tap(pad, input, "PinClear");
            Digits(pad, input, "1");
            Tap(pad, input, "PinSeparator");
            Digits(pad, input, "025");
            Assert.Equal(previous, owner.Text);
            Tap(pad, input, "RegisterNumber.Apply");
            await WaitFor(() => owner.Text == "1,025", token);
            Assert.False(Find<Button>(window, "TakeCash").IsEffectivelyEnabled);
            var mode = Find<Control>(window, "RegisterEgaisMode");
            input.Tap(mode);
            var excise = Find<TextBox>(window, "EgaisMarkInput");
            Assert.True(excise.IsFocused);
            window.KeyTextInput("SYNTHETIC-EGAIS");
            Assert.Equal("SYNTHETIC-EGAIS", excise.Text);
            input.Tap(mode);
            var search = Find<TextBox>(window, "StockSearch");
            Assert.True(search.IsFocused);
            const string syntheticDataMatrix = "]d201200000000001521FIXTURE\u001d91TEST";
            window.KeyTextInput(syntheticDataMatrix);
            Assert.Equal(syntheticDataMatrix, search.Text);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Control>(), c => c.IsEffectivelyVisible
                && (AutomationProperties.GetAutomationId(c) ?? "").StartsWith("TouchKeyboard", StringComparison.Ordinal));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task SensitiveActionDoesNotConfirmOnOpenAndCanBeCancelledByTouch() => Run(async (_, input, token) =>
    {
        // The confirmation needs an owner window, not a register session.
        // StockWindow.Opened starts asynchronous SQLite initialization. That
        // unrelated worker can still hold the database when Windows tears down
        // this short-lived fixture, even after the window has closed.
        var owner = new Window { Width = 800, Height = 600 };
        owner.Show();
        try
        {
            // Access the shared internal dialog factory, not the checkout action handlers:
            // no device or financial state participates in this focused routing test.
            var factory = typeof(StockWindow).Assembly.GetType("Retail.Register.Desktop.TouchActionConfirmation")
                ?.GetMethod("ShowAsync", BindingFlags.Public | BindingFlags.Static);
            Assert.NotNull(factory);
            Task<bool> Open() => Assert.IsAssignableFrom<Task<bool>>(factory.Invoke(null,
                [owner, "Закрыть смену?", "Эмулятор, тестовая смена.", "Закрыть смену"]));

            var cancelled = Open();
            await WaitFor(() => owner.OwnedWindows.Any(w => w.IsVisible), token);
            Assert.False(cancelled.IsCompleted);
            input.Tap(Find<Button>(owner.OwnedWindows.Single(w => w.IsVisible), "CancelTouchAction"));
            Assert.False(await cancelled.WaitAsync(token));

            var confirmed = Open();
            await WaitFor(() => owner.OwnedWindows.Any(w => w.IsVisible), token);
            Assert.False(confirmed.IsCompleted);
            input.Tap(Find<Button>(owner.OwnedWindows.Single(w => w.IsVisible), "ConfirmTouchAction"));
            Assert.True(await confirmed.WaitAsync(token));
        }
        finally { owner.Close(); }
    });

    private static async Task Run(Func<string, TouchInput, CancellationToken, Task> test)
    {
        // Use Avalonia's assembly-owned dispatcher. The default PerTest isolation
        // still sets up and tears down the application for every dispatched scenario.
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(TouchTests).Assembly);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var data = Directory.CreateTempSubdirectory("retail-touch-");
        var previousData = Environment.GetEnvironmentVariable("RETAIL_REGISTER_DATA");
        var previousKey = Environment.GetEnvironmentVariable("RETAIL_REGISTER_TERMINAL_KEY");
        var previousKkt = Environment.GetEnvironmentVariable("RETAIL_KKT_DRIVER");
        Environment.SetEnvironmentVariable("RETAIL_REGISTER_DATA", data.FullName);
        Environment.SetEnvironmentVariable("RETAIL_REGISTER_TERMINAL_KEY", null);
        Environment.SetEnvironmentVariable("RETAIL_KKT_DRIVER", "emulator");
        try
        {
            await session.Dispatch(async () =>
            {
                using var input = new TouchInput();
                await test(data.FullName, input, timeout.Token);
                return true;
            }, timeout.Token);
        }
        finally
        {
            Environment.SetEnvironmentVariable("RETAIL_REGISTER_DATA", previousData);
            Environment.SetEnvironmentVariable("RETAIL_REGISTER_TERMINAL_KEY", previousKey);
            Environment.SetEnvironmentVariable("RETAIL_KKT_DRIVER", previousKkt);
            // StockWindow construction uses local SQLite. Dispose idle pooled file handles on Windows.
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            data.Delete(recursive: true);
        }
    }

    private static async Task WaitFor(Func<bool> ready, CancellationToken token)
    {
        while (!ready())
            await Task.Delay(20, token);
    }

    private static void SetEmployees(RegisterLoginPane pane, params PinEmployee[] employees) =>
        typeof(RegisterLoginPane).GetMethod("SetEmployees", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(pane, [employees]);

    private static string TakePin(RegisterLoginPane pane) =>
        (string)typeof(RegisterLoginPane).GetMethod("TakePin", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(pane, null)!;

    private static ComboBoxItem ComboOption(Window window, PinEmployee employee)
    {
        Flush();
        return Assert.Single(window.GetVisualDescendants().OfType<ComboBoxItem>(), item => item.IsEffectivelyVisible
            && (Equals(item.Content, employee) || Equals(item.DataContext, employee)));
    }

    private static async Task<Window> OpenNumber(Window window, TouchInput input, string id, CancellationToken token)
    {
        Tap(window, input, "RegisterNumber." + id);
        await WaitFor(() => window.OwnedWindows.Any(child => child.IsVisible), token);
        return Assert.Single(window.OwnedWindows, child => child.IsVisible);
    }

    private static void Tap(Window window, TouchInput input, string id) => input.Tap(Find<Button>(window, id));

    private static void Digits(Window window, TouchInput input, string text)
    {
        foreach (var digit in text) Tap(window, input, "Pin" + digit);
    }

    private static Point PointInWindow(Control target)
    {
        var top = Assert.IsAssignableFrom<TopLevel>(TopLevel.GetTopLevel(target));
        Assert.True(target.Bounds.Width > 0 && target.Bounds.Height > 0,
            $"Target {AutomationProperties.GetAutomationId(target)} is not laid out.");
        var point = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), top);
        Assert.NotNull(point);
        Assert.True(new Rect(top.ClientSize).Contains(point.Value),
            $"Target {AutomationProperties.GetAutomationId(target)} is outside the window at {point}.");
        return point.Value;
    }

    private static T Find<T>(Window w, string id) where T : Control
    {
        Flush();
        return Assert.Single(w.GetVisualDescendants().OfType<T>(), item => item.IsEffectivelyVisible &&
            (AutomationProperties.GetAutomationId(item) == id || item.Name == id));
    }

    private static bool Visible(Window w, string id)
    {
        Flush();
        return w.GetVisualDescendants().OfType<Control>().Any(item => item.IsEffectivelyVisible &&
            AutomationProperties.GetAutomationId(item) == id);
    }

    private static void Flush()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    // Avalonia.Headless has no public touch driver. Feed TouchBegin/TouchEnd to its
    // input callback to exercise hit-testing and routed touch, not Button.Click or KeyPress.
    // The pinned Headless implementation exposes its private platform root only through
    // the concrete implementation; keep that version-specific detail in this test helper.
    private sealed class TouchInput : IDisposable
    {
        private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private static readonly ConstructorInfo Event = typeof(RawTouchEventArgs).GetConstructor(Instance, binder: null,
            [typeof(IInputDevice), typeof(ulong), typeof(IInputRoot), typeof(RawPointerEventType), typeof(Point),
                typeof(RawInputModifiers), typeof(long)], modifiers: null)
            ?? throw new InvalidOperationException("Avalonia.Headless touch input signature changed.");
        private readonly Dictionary<TopLevel, TouchDevice> _devices = [];
        private long _sequence;
        private ulong _timestamp;
        public void Tap(Control target)
        {
            var top = Assert.IsAssignableFrom<TopLevel>(TopLevel.GetTopLevel(target));
            Assert.True(target.IsEffectivelyEnabled);
            var position = PointInWindow(target);
            var impl = Assert.IsAssignableFrom<Avalonia.Platform.ITopLevelImpl>(top.PlatformImpl);
            var root = Assert.IsAssignableFrom<IInputRoot>(impl.GetType().GetProperty("InputRoot")?.GetValue(impl));
            var post = Assert.IsType<Action<RawInputEventArgs>>(impl.GetType().GetProperty("Input", Instance)?.GetValue(impl));
            if (!_devices.TryGetValue(top, out var device))
                _devices.Add(top, device = Assert.IsType<TouchDevice>(Activator.CreateInstance(typeof(TouchDevice), nonPublic: true)));
            var id = ++_sequence;
            // Do not simulate double-tap. Each pressed/released pair is a single touch.
            _timestamp += 1000;
            post(Create(RawPointerEventType.TouchBegin, _timestamp));
            post(Create(RawPointerEventType.TouchEnd, _timestamp + 10));
            RawInputEventArgs Create(RawPointerEventType type, ulong timestamp) =>
                (RawInputEventArgs)Event.Invoke([device, timestamp, root, type, position, RawInputModifiers.None, id]);
            Flush();
        }

        public void Dispose()
        {
            foreach (var device in _devices.Values)
                ((IDisposable)device).Dispose();
        }
    }
}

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

namespace Retail.Register.Desktop.Tests;

public sealed class TouchTests
{
    private const string Keyboard = "TouchKeyboard.";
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
            TapKeyboard(window, input, "Barcode");
            Enter(window, input, "2000000000014");
            Key(window, input, "Backspace");
            Enter(window, input, "5");
            Key(window, input, "Done");
            Assert.Equal("2000000000015", Find<TextBox>(window, "Barcode").Text);
            Assert.Empty(Directory.GetFiles(Path.Combine(data, "receipts"), "*.json"));
            input.Tap(Find<Button>(window, "Sell"));
            await WaitFor(() => Directory.EnumerateFiles(Path.Combine(data, "receipts"), "*.json").Any(), token);
            var receipt = await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(Path.Combine(data, "receipts"), "*.json")), token);
            Assert.Contains("2000000000015", receipt);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task StockLoginSupportsRussianEditingAndProtectedPassword() => Run((_, input, _) =>
    {
        var window = new StockWindow { Width = 800, Height = 600 };
        window.Show();
        try
        {
            TapKeyboard(window, input, "ServerAddress");
            Key(window, input, "SelectAll");
            Enter(window, input, "https");
            Key(window, input, "Symbols");
            Enter(window, input, "://[::1]:5080");
            Key(window, input, "Done");
            Assert.Equal("https://[::1]:5080", Find<TextBox>(window, "ServerAddress").Text);

            var login = Find<TextBox>(window, "UserLogin");
            input.Tap(login); // The field itself opens the keyboard for actual touch (rather than mouse).
            Key(window, input, "Language");
            Enter(window, input, "кэс");
            Key(window, input, "Left");
            Key(window, input, "Backspace");
            Enter(window, input, "а");
            Key(window, input, "Done");
            Assert.Equal("кас", login.Text);
            Assert.False(Visible(window, "TouchKeyboard"));

            var password = Find<TextBox>(window, "UserPassword");
            TapKeyboard(window, input, "UserPassword");
            Key(window, input, "Shift");
            Enter(window, input, "C");
            Key(window, input, "Shift");
            Enter(window, input, "ash");
            Key(window, input, "Symbols");
            Enter(window, input, "12@");
            Assert.DoesNotContain("Cash12@", Find<TextBlock>(window, Keyboard + "Preview").Text);
            Key(window, input, "Done");
            Assert.Equal("Cash12@", password.Text);
            Assert.NotEqual('\0', password.PasswordChar);
            TapKeyboard(window, input, "UserPassword");
            Key(window, input, "Numbers");
            Enter(window, input, "9");
            Key(window, input, "Cancel");
            Assert.Equal("Cash12@", password.Text);
            Assert.False(Visible(window, "TouchKeyboard"));
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task ReturnManagerAndReceiptFieldsRemainReachableInCompactWindow() => Run((_, input, _) =>
    {
        var window = new CashReturnWindow { Width = 640, Height = 520 };
        window.Show();
        try
        {
            TapKeyboard(window, input, "OriginalReturnReceipt");
            Enter(window, input, "ab");
            Key(window, input, "Numbers");
            Enter(window, input, "392");
            Key(window, input, "Numbers");
            Enter(window, input, "e");
            Key(window, input, "Numbers");
            Enter(window, input, "0091");
            Key(window, input, "Numbers");
            Enter(window, input, "c");
            Key(window, input, "Numbers");
            Enter(window, input, "2");
            Key(window, input, "Done");
            Assert.Equal("ab392e0091c2", Find<TextBox>(window, "OriginalReturnReceipt").Text);
            var manager = Find<TextBox>(window, "ReturnManagerLogin");
            TapKeyboard(window, input, "ReturnManagerLogin");
            Enter(window, input, "manager");
            Key(window, input, "Done");
            Assert.Equal("manager", manager.Text);

            var password = Find<TextBox>(window, "ReturnManagerPassword");
            TapKeyboard(window, input, "ReturnManagerPassword");
            Enter(window, input, "manager");
            Key(window, input, "Numbers");
            Enter(window, input, "42");
            Key(window, input, "Done");
            Assert.Equal("manager42", password.Text);
            Assert.NotEqual('\0', password.PasswordChar);
            Assert.False(Find<Button>(window, "SaveReturn").IsEffectivelyEnabled);
            input.Tap(Find<Button>(window, "CloseReturn"));
            Assert.False(window.IsVisible);
        }
        finally { if (window.IsVisible) window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task BonusCardAllowsLettersAndDigitsAndClosesByTouch() => Run((_, input, _) =>
    {
        var window = new BonusCardWindow { Width = 520 };
        window.Show();
        try
        {
            TapKeyboard(window, input, "BonusCardCode");
            Enter(window, input, "loyal");
            Key(window, input, "Numbers");
            Enter(window, input, "123");
            Key(window, input, "Done");
            Assert.Equal("loyal123", Find<TextBox>(window, "BonusCardCode").Text);
            Assert.False(Find<Button>(window, "ApplyBonusCard").IsEffectivelyEnabled);
            input.Tap(Find<Button>(window, "CloseBonusCard"));
            Assert.False(window.IsVisible);
        }
        finally { if (window.IsVisible) window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task SensitiveActionDoesNotConfirmOnOpenAndCanBeCancelledByTouch() => Run(async (_, input, token) =>
    {
        var owner = new StockWindow { Width = 800, Height = 600 };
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
        using var session = HeadlessUnitTestSession.StartNew(typeof(TouchTests));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var data = Directory.CreateTempSubdirectory("retail-touch-");
        var previous = Environment.GetEnvironmentVariable("RETAIL_REGISTER_DATA");
        Environment.SetEnvironmentVariable("RETAIL_REGISTER_DATA", data.FullName);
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
            Environment.SetEnvironmentVariable("RETAIL_REGISTER_DATA", previous);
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

    private static void TapKeyboard(Window w, TouchInput input, string id) =>
        input.Tap(Find<Button>(w, "TouchKeyboardOpen." + id));
    private static void Key(Window w, TouchInput input, string key) =>
        input.Tap(Find<Button>(w, Keyboard + key));
    private static void Enter(Window w, TouchInput input, string text)
    {
        foreach (var character in text)
            Key(w, input, "Key." + character);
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
            Assert.True(target.Bounds.Width > 0 && target.Bounds.Height > 0, $"Target {target.Name} is not laid out.");
            var position = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), top);
            Assert.NotNull(position);
            Assert.True(new Rect(top.ClientSize).Contains(position.Value), $"Target {target.Name} outside the window at {position}");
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
                (RawInputEventArgs)Event.Invoke([device, timestamp, root, type, position.Value, RawInputModifiers.None, id]);
            Flush();
        }

        public void Dispose()
        {
            foreach (var device in _devices.Values)
                ((IDisposable)device).Dispose();
        }
    }
}

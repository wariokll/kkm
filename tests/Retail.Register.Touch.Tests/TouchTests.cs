using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(Retail.Register.Desktop.Tests.TouchTests))]

namespace Retail.Register.Desktop.Tests;

public sealed partial class TouchTests
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<RegisterApplication>().UseHeadless(new());

    [Fact]
    public void NumericProfileDoesNotModifyScannerOnlyFieldsOrAuthentication()
    {
        Assert.Null(RegisterNumberEntry.For("EgaisMarkInput"));
        Assert.Null(RegisterNumberEntry.For("ReturnMark"));
        Assert.Null(RegisterNumberEntry.For("OriginalReceipt"));
        Assert.Null(RegisterNumberEntry.For("Password"));
        Assert.False(RegisterNumberEntry.For("Search")!.Decimal);
        Assert.True(RegisterNumberEntry.For("CashReceived")!.Decimal);
        Assert.True(RegisterNumberEntry.IsNumber("002000005", false));
        Assert.False(RegisterNumberEntry.IsNumber("1,2", false));
        Assert.True(RegisterNumberEntry.IsNumber("0,25", true));
        Assert.False(RegisterNumberEntry.IsNumber("1,2.3", true));
        Assert.False(RegisterNumberEntry.IsNumber("123\u001d", false));
        Assert.False(RegisterNumberEntry.IsNumber(",", true));
    }

    [Fact]
    public async Task NumericPanelAppliesVisibleDecimalWithoutRaisingEnterAndSupportsCancel()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(TouchTests).Assembly);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        await session.Dispatch(async () =>
        {
            var field = new TextBox { Name = "CashReceived", Text = "10" };
            AutomationProperties.SetAutomationId(field, "CashReceived");
            int entered = 0;
            field.KeyDown += (_, e) => { if (e.Key == Key.Enter) entered++; };
            var owner = new Window { Width = 480, Height = 300, Content = field };
            owner.Show();
            try
            {
                Update(owner);
                Tap(owner, "RegisterNumber.CashReceived");
                var pad = owner.OwnedWindows.Single();
                Assert.Equal("10", Find<TextBlock>(pad, "PinReadout").Text);
                Tap(pad, "PinClear");
                Tap(pad, "Pin2");
                Tap(pad, "PinSeparator");
                Tap(pad, "Pin5");
                Tap(pad, "RegisterNumber.Cancel");
                await Task.Yield();
                Update(owner);
                Assert.Equal("10", field.Text);

                Tap(owner, "RegisterNumber.CashReceived");
                pad = owner.OwnedWindows.Single();
                Tap(pad, "PinClear");
                Tap(pad, "Pin2");
                Tap(pad, "PinSeparator");
                Tap(pad, "Pin5");
                Tap(pad, "RegisterNumber.Apply");
                await Task.Yield();
                Update(owner);
                Assert.Equal("2,5", field.Text);
                Assert.Equal(0, entered);
                Assert.True(field.IsFocused);
                Assert.DoesNotContain(owner.GetVisualDescendants(),
                    visual => AutomationProperties.GetAutomationId(visual)?.StartsWith("TouchKeyboard", StringComparison.Ordinal) == true);
            }
            finally { owner.Close(); }
            return true;
        }, timeout.Token);
    }

    [Fact]
    public async Task CatalogUsesTouchPaginationAndOnlyReturnsAnExplicitChoice()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(TouchTests).Assembly);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        await session.Dispatch(async () =>
        {
            var owner = new Window { Width = 700, Height = 520 };
            owner.Show();
            try
            {
                var catalog = new RegisterCatalogBrowse(page => Enumerable.Range(page * 20, page == 2 ? 6 : 21)
                    .Select(index => new Retail.Inventory.V1.StockItem { ProductId = index.ToString(), Name = $"Товар {index:D2}" }).ToArray(),
                    () => []);
                var picked = catalog.ShowDialog<Retail.Inventory.V1.StockItem?>(owner);
                Update(catalog);
                Assert.False(Find<Button>(catalog, "RegisterCatalog.Previous").IsEnabled);
                Tap(catalog, "RegisterCatalog.Next");
                Tap(catalog, "RegisterCatalog.Next");
                Assert.Contains("3", Find<TextBlock>(catalog, "RegisterCatalog.Status").Text);
                Assert.False(Find<Button>(catalog, "RegisterCatalog.Next").IsEnabled);
                Assert.False(picked.IsCompleted);
                Assert.False(Find<Button>(catalog, "RegisterCatalog.Choose").IsEnabled);
                Find<ListBox>(catalog, "RegisterCatalog.List").SelectedIndex = 0;
                Tap(catalog, "RegisterCatalog.Choose");
                Assert.Equal("40", (await picked)!.ProductId);
            }
            finally { owner.Close(); }
            return true;
        }, timeout.Token);
    }

    [Theory]
    [InlineData(1180, 740)]
    [InlineData(800, 480)]
    [InlineData(640, 450)]
    public async Task CheckoutKeepsCatalogBasketAndSeparatePaymentTargetsInView(int width, int height)
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(TouchTests).Assembly);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        await session.Dispatch(async () =>
        {
            var key = Environment.GetEnvironmentVariable("RETAIL_REGISTER_TERMINAL_KEY");
            var directory = Environment.GetEnvironmentVariable("RETAIL_REGISTER_DATA");
            var scratch = Path.Combine(Path.GetTempPath(), "register-layout-" + Guid.NewGuid().ToString("N"));
            Environment.SetEnvironmentVariable("RETAIL_REGISTER_TERMINAL_KEY", null);
            Environment.SetEnvironmentVariable("RETAIL_REGISTER_DATA", scratch);
            var window = new StockWindow { Width = width, Height = height };
            window.FindControl<UserControl>("SignInPanel")!.IsVisible = false;
            window.FindControl<Grid>("StockPanel")!.IsVisible = true;
            window.Show();
            try
            {
                Update(window);
                var catalog = Find<ListBox>(window, "StockResults");
                var basket = Find<ListBox>(window, "BasketResults");
                Assert.InRange(catalog.Bounds.Height, 48, (double)height);
                Assert.InRange(basket.Bounds.Height, 48, (double)height);
                var payment = Find<Border>(window, "RegisterPaymentBar");
                var catalogEnd = catalog.TranslatePoint(new Point(catalog.Bounds.Width, 0), window)!.Value;
                var basketStart = basket.TranslatePoint(default, window)!.Value;
                var paymentStart = payment.TranslatePoint(default, window)!.Value;
                var compact = height < 560 || width < 790;
                Assert.True(catalogEnd.X <= basketStart.X);
                Assert.Equal(compact, window.FindControl<Panel>("CompactPaymentHost")!.IsVisible);
                if (compact)
                    Assert.True(paymentStart.Y >= basketStart.Y + basket.Bounds.Height);
                else
                    Assert.InRange(paymentStart.X, basketStart.X - 1, basketStart.X + 1);
                var cash = Find<Button>(window, "TakeCash");
                var card = Find<Button>(window, "TakeCard");
                var cashPosition = cash.TranslatePoint(default, window)!.Value;
                var cardPosition = card.TranslatePoint(default, window)!.Value;
                Assert.InRange(cash.Bounds.Height, 48, 480);
                Assert.InRange(card.Bounds.Height, 48, 480);
                Assert.True(cardPosition.X - cashPosition.X >= cash.Bounds.Width);
                Assert.True(cardPosition.X + card.Bounds.Width <= window.Bounds.Width);
                Assert.True(cashPosition.Y + cash.Bounds.Height <= window.Bounds.Height);
                var bonus = Find<TextBox>(window, "BonusPayment");
                bonus.IsVisible = true;
                Update(window);
                Assert.True(card.TranslatePoint(default, window)!.Value.Y + card.Bounds.Height <= window.Bounds.Height);
                Assert.True(basket.Bounds.Height >= 48);
                var exact = Find<Button>(window, "UseExactCash");
                var received = Find<TextBox>(window, "CashReceived");
                if (compact)
                {
                    Assert.True(received.TranslatePoint(new Point(received.Bounds.Width, 0), window)!.Value.X
                        <= bonus.TranslatePoint(default, window)!.Value.X);
                    Assert.True(bonus.TranslatePoint(new Point(bonus.Bounds.Width, 0), window)!.Value.X
                        <= exact.TranslatePoint(default, window)!.Value.X);
                }
                bonus.IsVisible = false;
                var mode = Find<ToggleButton>(window, "RegisterEgaisMode");
                // Opening the window refreshes employees once. No test terminal
                // key is set, so that task completes locally without a network call.
                while (!mode.IsEffectivelyEnabled)
                    await Task.Delay(20, timeout.Token);
                Update(window);
                Assert.True(Find<TextBox>(window, "StockSearch").IsEffectivelyVisible);
                Tap(window, mode);
                Assert.False(window.FindControl<TextBox>("Search")!.IsEffectivelyVisible);
                Assert.True(Find<TextBox>(window, "EgaisMarkInput").IsEffectivelyVisible);
                Tap(window, mode);
                Assert.True(Find<TextBox>(window, "StockSearch").IsEffectivelyVisible);
                Assert.False(window.FindControl<TextBox>("EgaisMarkInput")!.IsEffectivelyVisible);
            }
            finally
            {
                window.Close();
                Environment.SetEnvironmentVariable("RETAIL_REGISTER_TERMINAL_KEY", key);
                Environment.SetEnvironmentVariable("RETAIL_REGISTER_DATA", directory);
                if (Directory.Exists(scratch)) Directory.Delete(scratch, true);
            }
            return true;
        }, timeout.Token);
    }

    private static T Find<T>(Window window, string name) where T : Control => window.GetVisualDescendants().OfType<T>()
        .Single(control => AutomationProperties.GetAutomationId(control) == name);

    private static void Tap(Window window, string id)
    {
        Update(window);
        Tap(window, Find<Button>(window, id));
    }

    private static void Tap(Window window, Control control)
    {
        var location = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.NotNull(location);
        window.MouseDown(location!.Value, MouseButton.Left);
        window.MouseUp(location.Value, MouseButton.Left);
        Update(window);
    }

    private static void Update(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }
}

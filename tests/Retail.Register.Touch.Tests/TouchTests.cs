using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Retail.Register.Desktop.Tests;

public sealed class TouchTests
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<RegisterApplication>().UseHeadless(new());

    [Fact]
    public void TextEditingRetainsSelectionAndGraphemeBoundaries()
    {
        Assert.Equal(new TouchEdit("123", 2, 2), new TouchEdit("134", 1, 3).Insert("23", 3).Move(false));
        Assert.Equal(new TouchEdit("A?", 1, 1), new TouchEdit("A👩‍🔬?", 6, 6).Delete());
        Assert.Equal(new TouchEdit("ab", 1, 1), new TouchEdit("ab", 1, 1).Insert("c", 2));
        Assert.Equal(new TouchEdit("Aе\u0301B", 3, 3), new TouchEdit("Aе\u0301B", 1, 1).Move(true));
    }

    [Fact]
    public void ExpandedDialogFitsScaledMonitorWorkArea()
    {
        var monitor = new PixelRect(-800, -25, 800, 575);
        Assert.Equal(-25, KeyboardSurface.FitY(50, monitor, 460, 28, 1.25));
        Assert.Equal(31, KeyboardSurface.FitY(100, monitor, 390, 25, 1.25));
        Assert.Equal(8, KeyboardSurface.FitY(8, monitor, 390, 25, 1.25));
    }

    [Fact]
    public async Task PointerOpensKeyboardWithoutStealingScannerInputAndDoneDoesNotSubmit()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TouchTests));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.Dispatch(() =>
        {
            var field = new TextBox { Name = "Search" };
            int submitted = 0;
            field.KeyDown += (_, e) => { if (e.Key == Key.Enter) submitted++; };
            using var view = new TestView(field);
            field.Focus();
            // The HID scanner feeds the original field without bringing up the overlay.
            view.Window.KeyTextInput("200");
            Assert.Equal("200", field.Text);
            Assert.False(view.Has("TouchKeyboard"));
            view.Click("TouchKeyboardOpen.Search");
            Assert.True(field.IsFocused);
            var keyboard = view.Find<Border>("TouchKeyboard");
            var topLeft = keyboard.TranslatePoint(new Point(0, 0), view.Window)!.Value;
            var bottomRight = keyboard.TranslatePoint(new Point(keyboard.Bounds.Width, keyboard.Bounds.Height), view.Window)!.Value;
            Assert.InRange(topLeft.X + bottomRight.X, view.Window.Bounds.Width - 1, view.Window.Bounds.Width + 1);
            Assert.InRange(bottomRight.Y, view.Window.Bounds.Height - 15, view.Window.Bounds.Height);
            Assert.True(topLeft.Y >= field.Bounds.Bottom);
            view.Click("TouchKeyboard.Language");
            view.Click("TouchKeyboard.Key.ё");
            view.Click("TouchKeyboard.Shift");
            view.Click("TouchKeyboard.Key.Ж");
            view.Click("TouchKeyboard.Symbols");
            view.Click("TouchKeyboard.Key./");
            view.Click("TouchKeyboard.Backspace");
            view.Click("TouchKeyboard.Done");
            Assert.Equal("200ёЖ", field.Text);
            Assert.Equal(0, submitted);
            Assert.True(field.IsFocused);
            Assert.False(view.Has("TouchKeyboard"));

            view.Click("TouchKeyboardOpen.Search");
            view.Window.KeyTextInput("015");
            Assert.Equal("200ёЖ015", field.Text);
            view.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.False(view.Has("TouchKeyboard"));
            Assert.Equal(1, submitted);

            view.Click("TouchKeyboardOpen.Search");
            view.Click("TouchKeyboard.SelectAll");
            view.Click("TouchKeyboard.Key.a");
            view.Click("TouchKeyboard.Symbols");
            view.Click("TouchKeyboard.GroupSeparator");
            Assert.Contains("␝", view.Find<TextBlock>("TouchKeyboard.Preview").Text);
            view.Click("TouchKeyboard.Done");
            Assert.Equal("a\u001D", field.Text);
            Assert.Equal(1, submitted);
        }, timeout.Token);
    }

    [Fact]
    public async Task DynamicPasswordInputStaysMaskedAndCancelCannotUndoScanner()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TouchTests));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.Dispatch(() =>
        {
            using var view = new TestView(new TextBox { Name = "Disabled", IsReadOnly = true });
            var dynamicPassword = new TextBox { Name = "Password", PasswordChar = '●', MaxLength = 6 };
            ((StackPanel)view.Window.Content!).Children.Add(dynamicPassword);
            view.Click("TouchKeyboardOpen.Password");
            view.Click("TouchKeyboard.Key.a");
            view.Click("TouchKeyboard.Key.b");
            view.Click("TouchKeyboard.Symbols");
            Assert.False(view.Has("TouchKeyboard.GroupSeparator"));
            Assert.Equal("ab", dynamicPassword.Text);
            var preview = view.Find<TextBlock>("TouchKeyboard.Preview");
            Assert.Contains("скрыто", preview.Text);
            Assert.DoesNotContain("ab", preview.Text);
            view.Click("TouchKeyboard.Cancel");
            Assert.Equal("", dynamicPassword.Text);
            Assert.Null(preview.Text);

            view.Click("TouchKeyboardOpen.Password");
            view.Click("TouchKeyboard.Key.a");
            view.Window.KeyTextInput("scan");
            view.Click("TouchKeyboard.Cancel");
            Assert.Equal("ascan", dynamicPassword.Text);

            view.Click("TouchKeyboardOpen.Disabled");
            Assert.False(view.Has("TouchKeyboard"));
        }, timeout.Token);
    }

    private sealed class TestView : IDisposable
    {
        internal readonly Window Window;

        internal TestView(TextBox field)
        {
            Window = new Window
            {
                Width = 680, Height = 520, Content = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Top, Children = { field }
                }
            };
            Window.Show();
            Update();
        }

        internal bool Has(string id) => Window.GetVisualDescendants().Any(v => AutomationProperties.GetAutomationId(v) == id);
        internal T Find<T>(string id) where T : Control => Window.GetVisualDescendants().OfType<T>()
            .Single(v => AutomationProperties.GetAutomationId(v) == id);

        internal void Click(string id)
        {
            Update();
            var control = Find<Button>(id);
            Assert.True(control.Bounds.Width > 0 && control.Bounds.Height > 0, id);
            var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window);
            Assert.True(point.HasValue, id);
            Window.MouseDown(point!.Value, MouseButton.Left);
            Window.MouseUp(point.Value, MouseButton.Left);
            Update();
        }

        private void Update()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose() => Window.Close();
    }
}

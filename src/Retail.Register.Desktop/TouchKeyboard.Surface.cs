using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Retail.Register.Desktop;

internal sealed class KeyboardSurface : Border
{
    private enum Plane { Alphabet, Symbols, Numbers }

    internal TextBox Field { get; }
    private const char GroupSeparator = '\u001D';
    private readonly Window window;
    private readonly OverlayLayer overlay;
    private readonly Grid host;
    private readonly TextBlock preview;
    private readonly Grid toolbar;
    private readonly UniformGrid keys;
    private readonly ScrollViewer pad;
    private TouchEdit? original;
    private string? lastKeyboardText;
    private bool russian;
    private bool shift;
    private Plane plane;
    private int columns;
    private (double Height, SizeToContent Sizing, PixelPoint? Position)? oldSize;

    internal KeyboardSurface(Window window, OverlayLayer overlay, TextBox field)
    {
        this.window = window;
        this.overlay = overlay;
        Field = field;
        var numeric = field.Name is "AddQuantity" or "BasketQuantity" or "CashReceived"
            or "DrawerAmount" or "BonusPayment" or "ReturnQuantity" or "Barcode";
        plane = numeric ? Plane.Numbers : Plane.Alphabet;

        AutomationProperties.SetAutomationId(this, "TouchKeyboard");
        AutomationProperties.SetName(this, "Экранная клавиатура");
        Background = new SolidColorBrush(Color.Parse("#192639"));
        BorderBrush = new SolidColorBrush(Color.Parse("#52739A"));
        BorderThickness = new Thickness(1);
        Padding = new Thickness(8);
        CornerRadius = new CornerRadius(8);
        Margin = new Thickness(5);
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Bottom;
        preview = new TextBlock
        {
            FontSize = 17, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1, Margin = new Thickness(3, 0, 3, 3)
        };
        AutomationProperties.SetAutomationId(preview, "TouchKeyboard.Preview");
        toolbar = new Grid { ColumnDefinitions = new("*,*,*,*"), ColumnSpacing = 4 };
        keys = new UniformGrid { ColumnSpacing = 4, RowSpacing = 4 };
        pad = new ScrollViewer
        {
            Content = keys, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var footer = new Grid { ColumnDefinitions = new("*,*,*,*"), ColumnSpacing = 4 };
        Add(footer, ActionKey("←", "Left", () => Edit(state => state.Move(false)), "Курсор влево"), 0);
        Add(footer, ActionKey("→", "Right", () => Edit(state => state.Move(true)), "Курсор вправо"), 1);
        Add(footer, ActionKey("⌫", "Backspace", () => Edit(state => state.Delete()), "Удалить слева"), 2);
        Add(footer, ActionKey("Выделить", "SelectAll", () => Edit(state => new TouchEdit(state.Text, 0, state.Text.Length)), "Выделить весь текст"), 3);
        var completion = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 4 };
        Add(completion, ActionKey("Отмена", "Cancel", Cancel, "Отменить экранный ввод"), 0);
        var done = ActionKey("Готово", "Done", () => TouchKeyboard.Close(window), "Закрыть клавиатуру");
        done.Background = new SolidColorBrush(Color.Parse("#087467"));
        Add(completion, done, 1);

        var sheet = new Grid { RowDefinitions = new("Auto,Auto,*,Auto,Auto"), RowSpacing = 4 };
        sheet.Children.Add(preview);
        Grid.SetRow(toolbar, 1); sheet.Children.Add(toolbar);
        Grid.SetRow(pad, 2); sheet.Children.Add(pad);
        Grid.SetRow(footer, 3); sheet.Children.Add(footer);
        Grid.SetRow(completion, 4); sheet.Children.Add(completion);
        Child = sheet;
        // OverlayLayer lays children out like a canvas. Explicitly fill it with a
        // transparent host so keyboard alignment is relative to the window.
        host = new Grid { Children = { this } };
    }

    internal void Observe()
    {
        overlay.Children.Add(host);
        var bound = window.Screens.ScreenFromVisual(window);
        var available = bound?.WorkingArea.Height / bound?.Scaling ?? 460;
        var frame = Math.Max(0, (window.FrameSize?.Height ?? window.Bounds.Height) - window.Bounds.Height);
        var minimum = Math.Min(460, available - Math.Max(40, frame));
        if (window.Bounds.Height < minimum)
        {
            PixelPoint? originalPosition = null;
            if (bound != null)
            {
                var original = window.Position;
                var y = FitY(original.Y, bound.WorkingArea, minimum, frame, bound.Scaling);
                if (y != original.Y)
                {
                    originalPosition = original;
                    window.Position = new PixelPoint(original.X, y);
                }
            }
            oldSize = (window.Height, window.SizeToContent, originalPosition);
            window.SetCurrentValue(Window.SizeToContentProperty, SizeToContent.Manual);
            window.SetCurrentValue(HeightProperty, minimum);
        }
        Field.DetachedFromVisualTree += OnDetached;
        Field.LostFocus += OnFocusLost;
        Field.TextChanged += UpdatePreview;
        window.Closed += OnClosed;
        window.SizeChanged += OnResized;
        overlay.SizeChanged += OnResized;
        PositionAndReflow();
        UpdatePreview(null, null);
    }

    internal void Remove()
    {
        Field.DetachedFromVisualTree -= OnDetached;
        Field.LostFocus -= OnFocusLost;
        Field.TextChanged -= UpdatePreview;
        window.Closed -= OnClosed;
        window.SizeChanged -= OnResized;
        overlay.SizeChanged -= OnResized;
        overlay.Children.Remove(host);
        original = null;
        lastKeyboardText = null;
        preview.Text = null;
        if (oldSize is { } size)
        {
            window.SetCurrentValue(HeightProperty, size.Height);
            window.SetCurrentValue(Window.SizeToContentProperty, size.Sizing);
            if (size.Position is { } position) window.Position = position;
        }
    }

    internal static int FitY(int y, PixelRect area, double height, double frame, double scale) =>
        Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - (int)Math.Ceiling((height + Math.Max(12, frame)) * scale)));

    private void OnFocusLost(object? sender, RoutedEventArgs e) => TouchKeyboard.Close(window);
    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => TouchKeyboard.Close(window);
    private void OnClosed(object? sender, EventArgs e) => TouchKeyboard.Close(window);
    private void OnResized(object? sender, SizeChangedEventArgs e) => PositionAndReflow();

    private void UpdatePreview(object? sender, TextChangedEventArgs? e)
    {
        var description = AutomationProperties.GetName(Field) ?? Field.PlaceholderText ?? "Ввод";
        // Never copy a password, token or its length to the overlay/automation tree.
        if (Field.PasswordChar != '\0')
        {
            preview.Text = description + " · содержимое скрыто";
            return;
        }
        var text = Field.Text is { Length: > 240 } txt ? "…" + txt[^240..] : Field.Text;
        preview.Text = description + ": " + text?.Replace(GroupSeparator, '␝');
    }

    private void PositionAndReflow()
    {
        var width = overlay.Bounds.Width > 0 ? overlay.Bounds.Width : window.Bounds.Width;
        var height = overlay.Bounds.Height > 0 ? overlay.Bounds.Height : window.Bounds.Height;
        host.Width = Math.Max(0, width);
        host.Height = Math.Max(0, height);
        Width = Math.Max(0, Math.Min(820, width - 12));
        var p = Field.TranslatePoint(new Point(0, 0), overlay);
        VerticalAlignment = p is { Y: var y } && y > height / 2 ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        MaxHeight = Math.Max(0, height - 12);
        var count = Math.Clamp((int)(Width - 18) / 48, 4, 12);
        if (columns == count && keys.Children.Count != 0) return;
        columns = count;
        BuildKeys();
    }

    private void BuildKeys()
    {
        toolbar.Children.Clear();
        var alphabet = plane == Plane.Alphabet;
        var language = ActionKey(russian ? "РУС" : "ENG", "Language", () =>
        {
            russian = !russian; plane = Plane.Alphabet; shift = false; BuildKeys();
        }, "Переключить русский / английский");
        Add(toolbar, language, 0);
        Add(toolbar, ActionKey(shift ? "⇧ АБ" : "⇧ аб", "Shift", () =>
        {
            shift = !shift; plane = Plane.Alphabet; BuildKeys();
        }, "Переключить регистр"), 1);
        Add(toolbar, ActionKey(plane == Plane.Symbols ? (russian ? "АБВ" : "ABC") : "#+=", "Symbols", () =>
        {
            plane = plane == Plane.Symbols ? Plane.Alphabet : Plane.Symbols; BuildKeys();
        }, "Буквы / специальные символы"), 2);
        Add(toolbar, ActionKey(plane == Plane.Numbers ? (russian ? "АБВ" : "ABC") : "123", "Numbers", () =>
        {
            plane = plane == Plane.Numbers ? Plane.Alphabet : Plane.Numbers; BuildKeys();
        }, "Числа / буквы"), 3);

        keys.Children.Clear();
        keys.Columns = Math.Min(columns, plane == Plane.Numbers ? 5 : 12);
        var characters = plane switch
        {
            Plane.Numbers => "1234567890,.-+",
            Plane.Symbols => "1234567890@#$%&+-=_:;\"'()[]{}<>/\\|?!.,\u0060~^*№₽",
            _ => (russian ? "йцукенгшщзхъфывапролджэячсмитьбюё" : "qwertyuiopasdfghjklzxcvbnm") + ".,-_"
        };
        if (alphabet && shift) characters = characters.ToUpperInvariant();
        foreach (var character in characters)
            keys.Children.Add(ActionKey(character.ToString(), "Key." + character, () => Insert(character.ToString()), character.ToString(), true));
        if (plane == Plane.Symbols && Field.Name is ("Search" or "ReturnMark"))
            keys.Children.Add(ActionKey("GS", "GroupSeparator", () => Insert(GroupSeparator.ToString()), "Разделитель GS для кода маркировки", true));
        if (plane != Plane.Numbers)
            keys.Children.Add(ActionKey("␣", "Space", () => Insert(" "), "Пробел", true));
        pad.Offset = default;
    }

    private void Insert(string value) => Edit(state => state.Insert(value, Field.MaxLength));

    private void Edit(Func<TouchEdit, TouchEdit> change)
    {
        if (!TouchKeyboard.Editable(Field))
        {
            TouchKeyboard.Close(window);
            return;
        }
        var state = TouchEdit.Read(Field);
        if (lastKeyboardText != state.Text)
        {
            // An intervening scanner, native keyboard or business handler owns the new text.
            // Cancel must never overwrite that input with the previous snapshot.
            original = null;
            lastKeyboardText = null;
        }
        var edited = change(state);
        if (edited.Text != state.Text)
        {
            original ??= state;
            lastKeyboardText = edited.Text;
        }
        Apply(edited);
    }

    private void Apply(TouchEdit state)
    {
        if (Field.Text != state.Text) Field.SetCurrentValue(TextBox.TextProperty, state.Text);
        Field.CaretIndex = state.End;
        Field.SelectionStart = state.Start;
        Field.SelectionEnd = state.End;
    }

    private void Cancel()
    {
        if (TouchKeyboard.Editable(Field) && original is { } state && Field.Text == lastKeyboardText)
            Apply(state);
        TouchKeyboard.Close(window);
    }

    private static void Add(Grid grid, Button key, int index)
    {
        Grid.SetColumn(key, index);
        grid.Children.Add(key);
    }

    private static Button ActionKey(string text, string id, Action action, string accessible, bool character = false)
    {
        var button = new Button
        {
            Content = text, Focusable = false, FontSize = character ? 21 : 15, Padding = new Thickness(0),
            MinHeight = TouchStyles.TargetSize, MinWidth = TouchStyles.TargetSize,
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            Foreground = Brushes.White, Background = new SolidColorBrush(Color.Parse(character ? "#38526E" : "#27405A"))
        };
        AutomationProperties.SetAutomationId(button, "TouchKeyboard." + id);
        AutomationProperties.SetName(button, accessible);
        button.Click += (_, _) => action();
        return button;
    }
}

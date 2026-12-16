using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Retail.Register.Desktop;

internal static class TouchKeyboard
{
    private static readonly ConditionalWeakTable<Window, KeyboardSurface> opened = new();
    private static bool installed;

    internal static void Install()
    {
        if (installed) return;
        installed = true;
        TemplatedControl.TemplateAppliedEvent.AddClassHandler<TextBox>(AddLauncher, RoutingStrategies.Direct | RoutingStrategies.Bubble);
        InputElement.PointerPressedEvent.AddClassHandler<Window>(OnWindowPointer, RoutingStrategies.Tunnel, handledEventsToo: true);
        InputElement.KeyDownEvent.AddClassHandler<Window>(OnWindowKey, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private static void AddLauncher(TextBox field, TemplateAppliedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, field) || field.InnerRightContent != null) return;
        var id = AutomationProperties.GetAutomationId(field);
        if (string.IsNullOrEmpty(id)) id = field.Name;
        var key = new Button
        {
            Content = "⌨",
            Width = TouchStyles.TargetSize,
            MinHeight = TouchStyles.TargetSize,
            Padding = new Thickness(0),
            Focusable = false,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };
        AutomationProperties.SetAutomationId(key, "TouchKeyboardOpen." + (id ?? "TextBox"));
        AutomationProperties.SetName(key, "Экранная клавиатура: " +
            (AutomationProperties.GetName(field) ?? field.PlaceholderText ?? field.Name ?? "поле ввода"));
        ToolTip.SetTip(key, "Экранная клавиатура");
        key.Click += (_, _) => Open(field);
        field.InnerRightContent = key;
    }

    private static void OnWindowPointer(Window window, PointerPressedEventArgs e)
    {
        if (e.Source is not Visual source) return;
        var field = source as TextBox ?? source.FindAncestorOfType<TextBox>();
        if (opened.TryGetValue(window, out var current)
            && !ReferenceEquals(field, current.Field) && !ReferenceEquals(source, current)
            && !source.GetVisualAncestors().Contains(current))
            Close(window);
        if (field == null || e.Pointer.Type is not (PointerType.Touch or PointerType.Pen)) return;

        // Don't open from GotFocus: a scanner or autofocus can focus the search field repeatedly.
        // Leave the native pointer event alone so the field positions its caret normally.
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(TopLevel.GetTopLevel(field), window) && field.IsFocused) Open(field);
        }, DispatcherPriority.Input);
    }

    private static void OnWindowKey(Window window, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Escape or Key.Tab)
            Close(window); // A physical key remains unhandled and travels through the ordinary input route.
    }

    internal static bool Editable(TextBox field) =>
        field.IsEffectivelyEnabled && field.IsEffectivelyVisible && !field.IsReadOnly;

    internal static void Open(TextBox field)
    {
        if (!Editable(field) || TopLevel.GetTopLevel(field) is not Window window
            || OverlayLayer.GetOverlayLayer(field) is not { } overlay) return;
        if (opened.TryGetValue(window, out var current) && ReferenceEquals(current.Field, field))
        {
            field.Focus();
            return;
        }
        Close(window);
        if (!field.Focus()) return;
        var panel = new KeyboardSurface(window, overlay, field);
        opened.Add(window, panel);
        panel.Observe();
    }

    internal static void Close(Window window)
    {
        if (!opened.TryGetValue(window, out var panel)) return;
        opened.Remove(window);
        panel.Remove();
    }
}

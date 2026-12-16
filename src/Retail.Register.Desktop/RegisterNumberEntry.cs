using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Retail.Register.Desktop;

internal static class RegisterNumberEntry
{
    internal sealed record Field(string Title, bool Decimal);
    private static bool installed;

    internal static Field? For(string? name) => name switch
    {
        "Search" or "Barcode" => new("Штрихкод товара", false),
        "CardCode" => new("Номер карты покупателя", false),
        "AddQuantity" or "BasketQuantity" => new("Количество товара", true),
        "ReturnQuantity" => new("Количество к возврату", true),
        "CashReceived" => new("Получено от покупателя, ₽", true),
        "BonusPayment" => new("Оплатить бонусами", true),
        "DrawerAmount" => new("Сумма кассовой операции, ₽", true),
        _ => null
    };

    internal static void Install()
    {
        if (installed) return;
        installed = true;
        TemplatedControl.TemplateAppliedEvent.AddClassHandler<TextBox>(Attach, RoutingStrategies.Direct | RoutingStrategies.Bubble);
    }

    private static void Attach(TextBox box, TemplateAppliedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, box) || box.InnerRightContent != null || For(box.Name) is not { } field) return;
        var id = AutomationProperties.GetAutomationId(box);
        var button = new Button
        {
            Content = "123",
            Classes = { "numberKey" },
            MinWidth = TouchStyles.TargetSize,
            MinHeight = TouchStyles.TargetSize,
            Padding = new Thickness(6, 0),
            Focusable = false,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        AutomationProperties.SetAutomationId(button, "RegisterNumber." + (string.IsNullOrEmpty(id) ? box.Name : id));
        AutomationProperties.SetName(button, "Цифровой ввод: " + field.Title);
        button.Click += async (_, _) => await Open(box, field);
        box.InnerRightContent = button;
    }

    private static async Task Open(TextBox box, Field field)
    {
        if (box.IsReadOnly || !box.IsEffectivelyEnabled || TopLevel.GetTopLevel(box) is not Window owner) return;
        var before = box.Text;
        var dialog = CreateDialog(field, before);
        FitHeight(dialog, owner);
        var result = await dialog.ShowDialog<string?>(owner);
        // Keep the scanner's original target and don't overwrite a changed or suspended form.
        if (result != null && box.Text == before && box.IsEffectivelyEnabled && box.IsEffectivelyVisible && !box.IsReadOnly)
            box.SetCurrentValue(TextBox.TextProperty, result);
        if (owner is StockWindow stock && stock.RestoreScannerAfterNumber(box)) return;
        if (box.IsEffectivelyEnabled && box.IsEffectivelyVisible)
        {
            box.Focus();
            box.CaretIndex = box.Text?.Length ?? 0;
        }
    }

    internal static void FitHeight(Window dialog, Window owner)
    {
        if (owner.Screens.ScreenFromVisual(owner) is not { Scaling: > 0 } screen) return;
        var available = Math.Max(240, screen.WorkingArea.Height / screen.Scaling - 36);
        if (available < dialog.Height)
        {
            dialog.MinHeight = Math.Min(dialog.MinHeight, available);
            dialog.Height = available;
        }
    }

    internal static Window CreateDialog(Field field, string? initial)
    {
        var dialog = new Window
        {
            Title = field.Title, Width = 400, MinWidth = 320, Height = 455, MinHeight = 340,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        AutomationProperties.SetAutomationId(dialog, "RegisterNumber");
        var pad = new PinPad { IsMasked = false, DecimalSeparator = field.Decimal ? "," : null };
        if (initial is { Length: > 0 } && IsNumber(initial, field.Decimal))
            pad.SetValue(field.Decimal ? initial.Replace('.', ',') : initial);
        var header = new StackPanel
        {
            Spacing = 3,
            Children =
            {
                new TextBlock { Text = field.Title, Classes = { "screenTitle" }, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = "Значение изменится только после подтверждения.", Classes = { "detail" }, TextWrapping = TextWrapping.Wrap }
            }
        };
        var buttons = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 10 };
        var apply = new Button
        {
            Content = "Применить", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
            Classes = { "primary" }, IsEnabled = IsNumber(pad.Value, field.Decimal)
        };
        pad.ValueChanged += (_, _) => apply.IsEnabled = IsNumber(pad.Value, field.Decimal);
        apply.Click += (_, _) =>
        {
            if (IsNumber(pad.Value, field.Decimal)) dialog.Close(pad.Value);
        };
        var cancel = new Button
        {
            Content = "Назад", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
            IsCancel = true
        };
        cancel.Click += (_, _) => dialog.Close(null);
        AutomationProperties.SetAutomationId(cancel, "RegisterNumber.Cancel");
        AutomationProperties.SetAutomationId(apply, "RegisterNumber.Apply");
        Grid.SetColumn(apply, 1);
        buttons.Children.Add(cancel);
        buttons.Children.Add(apply);

        var rows = new Grid { Margin = new Thickness(12), RowDefinitions = new("Auto,*,Auto"), RowSpacing = 10 };
        var keypad = new ScrollViewer
        {
            Content = pad, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(keypad, 1);
        Grid.SetRow(buttons, 2);
        rows.Children.Add(header);
        rows.Children.Add(keypad);
        rows.Children.Add(buttons);
        dialog.Content = new Border { Margin = new Thickness(8), Classes = { "registerShell" }, Child = rows };
        return dialog;
    }

    internal static bool IsNumber(string value, bool allowDecimal) =>
        value.Any(char.IsAsciiDigit) &&
        value.All(c => char.IsAsciiDigit(c) || allowDecimal && c is ('.' or ',')) &&
        value.Count(c => c is '.' or ',') <= 1;
}

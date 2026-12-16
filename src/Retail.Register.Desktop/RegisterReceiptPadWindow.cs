using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Retail.Register.Desktop;

internal static class RegisterReceiptPadWindow
{
    internal static Task<string?> ShowAsync(Window owner, string previousValue)
    {
        var pad = new PinPad { IsMasked = false, AllowHex = true };
        pad.SetValue(previousValue.Trim());
        var cancel = new Button { Content = "Назад", IsCancel = true, MinHeight = 48, Margin = new Thickness(0, 0, 6, 0) };
        var use = new Button { Content = "Использовать номер", Classes = { "primary" }, MinHeight = 48 };
        AutomationProperties.SetAutomationId(cancel, "CancelReturnReceiptPad");
        AutomationProperties.SetAutomationId(use, "UseReturnReceiptNumber");
        pad.ValueChanged += (_, _) => use.IsEnabled = Normalize(pad.Value) is not null;
        use.IsEnabled = Normalize(pad.Value) is not null;
        var dialog = new Window
        {
            Title = "Номер чека", Width = 466, Height = 535, MinHeight = 395, MaxHeight = 535, MinWidth = 390,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Grid
            {
                Margin = new Thickness(12),
                RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 7,
                Children =
                {
                    new TextBlock { Text = "Введите последние 12 знаков номера чека или весь UUID без дефисов.", TextWrapping = TextWrapping.Wrap },
                    AtRow(new ScrollViewer { Content = pad }, 1),
                    AtRow(new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, use } }, 2)
                }
            }
        };
        var body = (Control)dialog.Content!;
        dialog.Content = null;
        dialog.Content = new Border { Margin = new Thickness(8), Classes = { "registerShell" }, Child = body };
        RegisterNumberEntry.FitHeight(dialog, owner);
        use.Click += (_, _) => dialog.Close(Normalize(pad.Value));
        cancel.Click += (_, _) => dialog.Close(null);
        return dialog.ShowDialog<string?>(owner);
    }

    private static Control AtRow(Control control, int row)
    {
        Grid.SetRow(control, row);
        return control;
    }

    private static string? Normalize(string value) =>
        value.Length == 12 && value.All(char.IsAsciiHexDigit) ? value.ToLowerInvariant()
            : Guid.TryParseExact(value, "N", out var id) ? id.ToString("D") : null;
}

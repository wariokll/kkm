using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Retail.Register.Desktop;

internal static class TouchActionConfirmation
{
    public static Task<bool> ShowAsync(Window owner, string title, string message, string action)
    {
        var back = new Button { Content = "Назад", IsCancel = true, MinHeight = 48, MinWidth = 100, Margin = new Thickness(0, 0, 8, 8) };
        var confirm = new Button { Content = action, Classes = { "danger" }, MinHeight = 48, MinWidth = 120, Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetAutomationId(back, "CancelTouchAction");
        AutomationProperties.SetAutomationId(confirm, "ConfirmTouchAction");

        var dialog = new Window
        {
            Title = title, Width = 480, MinWidth = 360, MaxHeight = 420, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = false,
            Content = new ScrollViewer
            {
                Content = new StackPanel
                {
                    Margin = new Thickness(18), Spacing = 14,
                    Children =
                    {
                        new TextBlock { Text = title, Classes = { "screenTitle" }, TextWrapping = TextWrapping.Wrap },
                        new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                        new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Children = { back, confirm } }
                    }
                }
            }
        };
        var body = (Control)dialog.Content!;
        dialog.Content = null;
        dialog.Content = new Border { Margin = new Thickness(8), Classes = { "registerShell" }, Child = body };
        dialog.Opened += (_, _) => back.Focus();
        back.Click += (_, _) => dialog.Close(false);
        confirm.Click += (_, _) => dialog.Close(true);
        return dialog.ShowDialog<bool>(owner);
    }
}

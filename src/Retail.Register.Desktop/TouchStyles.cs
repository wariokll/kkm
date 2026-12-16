using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Styling;

namespace Retail.Register.Desktop;

internal static class TouchStyles
{
    internal const double TargetSize = 44;

    internal static void AddTo(Styles styles)
    {
        styles.Add(MinHeight<Button>());
        styles.Add(MinHeight<TextBox>());
        styles.Add(MinHeight<ComboBox>());
        styles.Add(MinHeight<CheckBox>());
        styles.Add(MinHeight<ListBoxItem>());
        styles.Add(MinHeight<ComboBoxItem>());
    }

    private static Style MinHeight<T>() where T : Control => new(s => s.OfType<T>())
    {
        Setters = { new Setter(Layoutable.MinHeightProperty, TargetSize) }
    };
}

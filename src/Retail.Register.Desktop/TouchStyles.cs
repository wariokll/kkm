using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace Retail.Register.Desktop;

internal static class TouchStyles
{
    internal const double TargetSize = 48;

    internal static void AddTo(Styles styles)
    {
        styles.Add(MinHeight<Button>());
        styles.Add(MinHeight<ToggleButton>());
        styles.Add(MinHeight<TextBox>());
        styles.Add(MinHeight<ComboBox>());
        styles.Add(MinHeight<CheckBox>());
        styles.Add(MinHeight<ListBoxItem>());
        styles.Add(MinHeight<ComboBoxItem>());
        styles.Add(new Style(s => s.OfType<Button>())
        {
            Setters =
            {
                new Setter(Layoutable.MinWidthProperty, TargetSize),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(12, 6)),
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(8)),
                new Setter(TemplatedControl.FontSizeProperty, 15d)
            }
        });
        styles.Add(ButtonColor("primary", "#006454", "#FFFFFF"));
        styles.Add(ButtonColor("danger", "#F8E6E3", "#81291F"));
    }

    private static Style ButtonColor(string role, string bg, string fg) => new(s => s.OfType<Button>().Class(role))
    {
        Setters =
        {
            new Setter(TemplatedControl.BackgroundProperty, new SolidColorBrush(Color.Parse(bg))),
            new Setter(TemplatedControl.ForegroundProperty, new SolidColorBrush(Color.Parse(fg))),
            new Setter(TemplatedControl.FontWeightProperty, FontWeight.SemiBold)
        }
    };

    private static Style MinHeight<T>() where T : Control => new(s => s.OfType<T>())
    {
        Setters = { new Setter(Layoutable.MinHeightProperty, TargetSize) }
    };
}

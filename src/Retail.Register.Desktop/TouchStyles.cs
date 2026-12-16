using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace Retail.Register.Desktop;

internal static class TouchStyles
{
    internal const double TargetSize = 48;
    internal static readonly Color Accent = Color.Parse("#14665B");
    private static readonly IBrush Canvas = Brush("#F0F5F3");
    private static readonly IBrush Surface = Brushes.White;
    private static readonly IBrush Soft = Brush("#F5FAF8");
    private static readonly IBrush Selected = Brush("#E0F2EA");
    private static readonly IBrush Line = Brush("#CCDCD6");
    private static readonly IBrush ControlLine = Brush("#78988F");
    private static readonly IBrush Text = Brush("#17382F");
    private static readonly IBrush Muted = Brush("#47655C");
    private static readonly IBrush Action = new SolidColorBrush(Accent);
    private static readonly IBrush ActionHover = Brush("#104F46");
    private static readonly IBrush ActionPressed = Brush("#0A3D36");
    private static readonly IBrush Danger = Brush("#F9EBE8");
    private static readonly IBrush DangerInk = Brush("#872F25");
    private static readonly IBrush Warning = Brush("#74430D");

    internal static FluentTheme CreateTheme()
    {
        var theme = new FluentTheme();
        theme.Palettes[ThemeVariant.Light] = new ColorPaletteResources { Accent = Accent };
        return theme;
    }

    internal static void AddTo(Styles styles)
    {
        foreach (var (key, value) in new (string, IBrush)[]
        {
            ("RegisterCanvas", Canvas), ("RegisterSurface", Surface), ("RegisterText", Text),
            ("RegisterMuted", Muted), ("RegisterLine", Line), ("RegisterAccent", Action),
            ("RegisterSoft", Soft), ("RegisterSelected", Selected), ("RegisterDangerInk", DangerInk)
        })
            styles.Resources[key] = value;

        styles.Add(MinHeight<Button>());
        styles.Add(MinHeight<ToggleButton>());
        styles.Add(MinHeight<TextBox>());
        styles.Add(MinHeight<ComboBox>());
        styles.Add(MinHeight<CheckBox>());
        styles.Add(MinHeight<ListBoxItem>());
        styles.Add(MinHeight<ComboBoxItem>());
        styles.Add(new Style(s => s.OfType<Window>())
        {
            Setters = { new Setter(TemplatedControl.BackgroundProperty, Canvas), new Setter(TemplatedControl.ForegroundProperty, Text) }
        });
        styles.Add(new Style(s => s.OfType<Button>())
        {
            Setters =
            {
                new Setter(Layoutable.MinWidthProperty, TargetSize),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(11, 6)),
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(8)),
                new Setter(TemplatedControl.FontSizeProperty, 15d),
                new Setter(TemplatedControl.FontWeightProperty, FontWeight.SemiBold),
                new Setter(TemplatedControl.BackgroundProperty, Surface),
                new Setter(TemplatedControl.BorderBrushProperty, ControlLine),
                new Setter(ContentControl.VerticalContentAlignmentProperty, VerticalAlignment.Center),
                new Setter(TemplatedControl.ForegroundProperty, Text)
            }
        });
        styles.Add(new Style(s => s.OfType<Button>().Class("numberKey"))
        {
            Setters =
            {
                new Setter(TemplatedControl.FontSizeProperty, 13d),
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(0, 7, 7, 0)),
                new Setter(TemplatedControl.BackgroundProperty, Selected)
            }
        });
        styles.Add(new Style(s => s.OfType<ToggleButton>().Class("scanMode"))
        {
            Setters =
            {
                new Setter(TemplatedControl.BackgroundProperty, Surface),
                new Setter(TemplatedControl.BorderBrushProperty, ControlLine),
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(8)),
                new Setter(ContentControl.VerticalContentAlignmentProperty, VerticalAlignment.Center),
                new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Center)
            }
        });
        styles.Add(ButtonColor("primary", Action, Surface, Action));
        styles.Add(ButtonColor("danger", Danger, DangerInk, Line));
        styles.Add(ButtonState("primary", ":pointerover", ActionHover, Surface));
        styles.Add(ButtonState("primary", ":pressed", ActionPressed, Surface));
        styles.Add(ButtonState("danger", ":pointerover", Brush("#F2DAD4"), DangerInk));
        styles.Add(ButtonState("danger", ":pressed", Brush("#EACBC2"), DangerInk));

        styles.Add(Box("registerShell", Surface, new Thickness(1), new CornerRadius(14), true));
        styles.Add(Box("registerHeader", Soft, new Thickness(0, 0, 0, 1)));
        styles.Add(Box("catalogPane", Surface, new Thickness(0, 1, 0, 0)));
        styles.Add(Box("receiptPane", Soft, new Thickness(1, 1, 0, 0)));
        styles.Add(Box("paymentArea", Soft, new Thickness(0, 1, 0, 0)));
        styles.Add(Box("operationSection", Surface, new Thickness(0, 0, 0, 1)));
        styles.Add(Box("loginBanner", Selected, new Thickness(0, 0, 1, 0)));
        styles.Add(Box("pinReadout", Soft, new Thickness(1), new CornerRadius(8)));
        styles.Add(Type("screenTitle", 24, Text, FontWeight.Bold));
        styles.Add(Type("sectionTitle", 17, Text, FontWeight.SemiBold));
        styles.Add(Type("detail", 13, Muted, FontWeight.Normal));
        styles.Add(Type("warning", 14, Warning, FontWeight.SemiBold));
        styles.Add(new Style(s => s.OfType<TabControl>().Class("registerNavigation"))
        {
            Setters = { new Setter(TemplatedControl.PaddingProperty, new Thickness(0)) }
        });
        styles.Add(new Style(s => s.OfType<TabControl>().Class("registerNavigation").Descendant().OfType<TabItem>())
        {
            Setters =
            {
                new Setter(Layoutable.MinHeightProperty, TargetSize),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(16, 5)),
                new Setter(TemplatedControl.FontWeightProperty, FontWeight.SemiBold),
                new Setter(TemplatedControl.FontSizeProperty, 15d)
            }
        });
        styles.Add(new Style(s => s.OfType<ListBox>().Class("registerRows"))
        {
            Setters =
            {
                new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent),
                new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0))
            }
        });
        styles.Add(new Style(s => s.OfType<ListBox>().Class("registerRows").Descendant().OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(TemplatedControl.PaddingProperty, new Thickness(10, 5)),
                new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch)
            }
        });
    }

    private static IBrush Brush(string color) => new SolidColorBrush(Color.Parse(color));

    private static Style ButtonColor(string role, IBrush background, IBrush text, IBrush border) => new(s => s.OfType<Button>().Class(role))
    {
        Setters =
        {
            new Setter(TemplatedControl.BackgroundProperty, background),
            new Setter(TemplatedControl.ForegroundProperty, text),
            new Setter(TemplatedControl.BorderBrushProperty, border)
        }
    };

    private static Style ButtonState(string role, string state, IBrush background, IBrush text) =>
        new(s => s.OfType<Button>().Class(role).Class(state).Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, background),
                new Setter(ContentPresenter.ForegroundProperty, text),
                new Setter(ContentPresenter.BorderBrushProperty, background)
            }
        };

    private static Style Box(string role, IBrush fill, Thickness border, CornerRadius radius = default, bool clip = false) =>
        new(s => s.OfType<Border>().Class(role))
        {
            Setters =
            {
                new Setter(Border.BackgroundProperty, fill),
                new Setter(Border.BorderBrushProperty, Line),
                new Setter(Border.BorderThicknessProperty, border),
                new Setter(Border.CornerRadiusProperty, radius),
                new Setter(Visual.ClipToBoundsProperty, clip)
            }
        };

    private static Style Type(string role, double size, IBrush color, FontWeight weight) => new(s => s.OfType<TextBlock>().Class(role))
    {
        Setters =
        {
            new Setter(TextBlock.FontSizeProperty, size),
            new Setter(TextBlock.ForegroundProperty, color),
            new Setter(TextBlock.FontWeightProperty, weight)
        }
    };

    private static Style MinHeight<T>() where T : Control => new(s => s.OfType<T>())
    {
        Setters = { new Setter(Layoutable.MinHeightProperty, TargetSize) }
    };
}

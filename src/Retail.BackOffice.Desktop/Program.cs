using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace Retail.BackOffice.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args) =>
        AppBuilder.Configure<OfficeApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
}

public sealed class OfficeApp : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new OfficeWindow();
        base.OnFrameworkInitializationCompleted();
    }
}

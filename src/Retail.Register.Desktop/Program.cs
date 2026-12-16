using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using System.Text.Json;

namespace Retail.Register.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--kkt-status"])
        {
            try
            {
                var fiscal = FiscalConfiguration.Read();
                var directory = Directory.CreateDirectory(StockWindow.RegisterDataPath());
                var status = fiscal.Create(directory.FullName).ReadStatusAsync(CancellationToken.None).GetAwaiter().GetResult();
                Console.WriteLine(JsonSerializer.Serialize(status));
                return 0;
            }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                Console.Error.WriteLine(problem.Message);
                return 1;
            }
        }
        return AppBuilder.Configure<RegisterApplication>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }
}

public sealed class RegisterApplication : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        TouchStyles.AddTo(Styles);
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
        RegisterNumberEntry.Install();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            try
            {
                desktop.MainWindow = desktop.Args?.Contains("--demo") == true ? new RegisterWindow() : new StockWindow(FiscalConfiguration.Read());
            }
            catch (PoscenterException problem)
            {
                desktop.MainWindow = new Window
                {
                    Title = "Настройки ККТ",
                    Width = 480,
                    SizeToContent = SizeToContent.Height,
                    Content = new TextBlock { Text = problem.Message, Margin = new Thickness(24), TextWrapping = Avalonia.Media.TextWrapping.Wrap }
                };
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}


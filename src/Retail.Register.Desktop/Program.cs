using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using System.Text.Json;
using Retail.Register;

namespace Retail.Register.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
#if EXACT_LOT_FIXTURE
        if (args is ["--exact-lot-fixture"])
            return AppBuilder.Configure<RegisterApplication>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
        Console.Error.WriteLine("Эта учебная сборка запускается только с --exact-lot-fixture и не открывает рабочую кассу.");
        return 78;
#else
        if (args.Contains("--exact-lot-fixture", StringComparer.Ordinal))
        {
            Console.Error.WriteLine("Для --exact-lot-fixture нужна отдельная учебная сборка.");
            return 78;
        }
        if (args is ["--managed-register-capabilities"])
        {
            return RegisterMaintenance.PrintCapabilities();
        }
        if (args is ["--managed-register-cipher-contract"])
        {
            Console.WriteLine("retail-register-cipher-probe:1");
            return 0;
        }
        if (args is ["--managed-register-cipher-readiness"])
        {
            return CipherMaintenance.Readiness();
        }
        if (!RegisterMaintenance.AllowsLaunch())
        {
            Console.Error.WriteLine("Эта учебная касса запускается только через локальный менеджер обновлений.");
            return 78;
        }
        if (args is ["--kkt-status"])
        {
            return PrintFiscalStatus();
        }
        try
        {
            RegisterDatabase.ConfigureFromEnvironment();
        }
        catch (InvalidOperationException failure)
        {
            Console.Error.WriteLine(failure.Message);
            RegisterApplication.StartupProblem = failure.Message;
        }
        return AppBuilder.Configure<RegisterApplication>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
#endif
    }

    private static int PrintFiscalStatus()
    {
        try
        {
            var fiscal = FiscalConfiguration.Read(statusOnly: true);
            FiscalDeviceStatus status;
            if (fiscal.UsesSerial)
            {
                // No cashier journal, SQLCipher key or local cache is needed to read the physical device.
                status = fiscal.ReadSerialStatus();
            }
            else
            {
                RegisterDatabase.ConfigureFromEnvironment();
                var directory = Directory.CreateDirectory(StockWindow.RegisterDataPath());
                status = fiscal.Create(directory.FullName).ReadStatusAsync(CancellationToken.None).GetAwaiter().GetResult();
            }
            Console.WriteLine(JsonSerializer.Serialize(status));
            return 0;
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException
            or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            Console.Error.WriteLine(problem.Message);
            return 1;
        }
    }
}

public sealed class RegisterApplication : Application
{
    internal static string? StartupProblem { get; set; }

    public override void Initialize()
    {
        Styles.Add(TouchStyles.CreateTheme());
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
#if EXACT_LOT_FIXTURE
                if (desktop.Args is ["--exact-lot-fixture"])
                {
                    desktop.MainWindow = ExactLotFixtureWindow.CreateFromEnvironment();
                    base.OnFrameworkInitializationCompleted();
                    return;
                }
#endif
                desktop.MainWindow = StartupProblem is { } problem
                    ? ErrorWindow("Касса не запущена", problem)
                    : desktop.Args?.Contains("--demo") == true
                        ? new RegisterWindow()
                        : new StockWindow(FiscalConfiguration.Read());
            }
            catch (PoscenterException failure)
            {
                desktop.MainWindow = ErrorWindow("Настройки ККТ", failure.Message);
            }
            catch (UnsupportedStockCacheSchemaException failure)
            {
                desktop.MainWindow = ErrorWindow("Кассовая база не открылась", failure.Message);
            }
            catch (Microsoft.Data.Sqlite.SqliteException) when (RegisterDatabase.EncryptionEnabled)
            {
                desktop.MainWindow = ErrorWindow("Кассовая база не открылась",
                    "Не удалось открыть зашифрованную кассовую базу. Обратитесь к администратору. Не заменяйте файлы кассы вручную.");
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static Window ErrorWindow(string title, string message)
    {
        var close = new Button { Content = "Закрыть", MinHeight = 48, MinWidth = 120 };
        var window = new Window
        {
            Title = title,
            Width = 480,
            SizeToContent = SizeToContent.Height,
            Content = new StackPanel
            {
                Margin = new Thickness(24),
                Spacing = 16,
                Children =
                {
                    new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    close
                }
            }
        };
        close.Click += (_, _) => window.Close();
        return window;
    }
}


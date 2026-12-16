using Microsoft.Data.Sqlite;

namespace Retail.Register.Desktop;

// Control one explicitly enrolled emulator/data directory. Does not authorize
// a remote action or bypass hardware checks. An unclaimed launch fails closed.
internal static class RegisterMaintenance
{
    internal static int PrintCapabilities()
    {
        // Read actual schema revisions produced by this binary. Never open
        // live register data or interrogate a physical device for a manifest.
        var directory = Directory.CreateTempSubdirectory("retail-release-probe-");
        try
        {
            var stock = Path.Combine(directory.FullName, "stock.db");
            var fiscal = Path.Combine(directory.FullName, "fiscal.db");
            var terminal = Path.Combine(directory.FullName, "terminal.db");
            _ = new StockCache(stock);
            _ = new CashFiscalEmulator(fiscal).ReadStatusAsync(CancellationToken.None).GetAwaiter().GetResult();
            _ = new CardTerminalEmulator(terminal).FindAsync(
                new(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), 1),
                CancellationToken.None).GetAwaiter().GetResult();
            Console.WriteLine($"retail-register-maintenance:1:stock={Schema(stock)}:fiscal={Schema(fiscal)}:terminal={Schema(terminal)}");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            Console.Error.WriteLine("Не удалось проверить схему учебной кассы.");
            return 1;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static long Schema(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        connection.Open();
        using var query = connection.CreateCommand();
        query.CommandText = "PRAGMA user_version";
        return (long)query.ExecuteScalar()!;
    }

    internal static bool OwnsEmulatorLease(string data)
    {
        var token = Environment.GetEnvironmentVariable("RETAIL_REGISTER_UPDATE_LEASE");
        var lease = Path.Combine(data, ".retail-release.lock");
        return Environment.GetEnvironmentVariable("RETAIL_KKT_DRIVER") == "emulator"
            && token is { Length: 32 } && token.All(char.IsAsciiHexDigit)
            && (File.GetAttributes(lease) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0
            && File.ReadAllText(lease).Trim() == token;
    }

    internal static bool AllowsLaunch()
    {
        try
        {
            var data = StockWindow.RegisterDataPath();
            var marker = Path.Combine(data, ".retail-managed");
            // File.Exists returns false on I/O failures. Enumerate attributes
            // explicitly so a read-denied enrollment is not ignored.
            try { _ = File.GetAttributes(marker); }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            var binding = File.ReadAllText(marker).Trim();
            if (binding != "retail-managed-emulator:1" &&
                !(binding.StartsWith("retail-managed-emulator:2:", StringComparison.Ordinal) &&
                  binding["retail-managed-emulator:2:".Length..] is { Length: 32 } id &&
                  id.All(char.IsAsciiHexDigit)))
                return false;
            return OwnsEmulatorLease(data);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}

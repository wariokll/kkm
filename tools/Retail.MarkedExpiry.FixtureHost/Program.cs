using System.Globalization;
using Npgsql;
using Retail.Server;

if (args is not [var file] || !File.Exists(file)
    || Environment.GetEnvironmentVariable("Integrations__EnableEmulator") != "true")
{
    throw new InvalidOperationException("The isolated marked-expiry test host requires emulators and an existing test clock file.");
}
var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Journal")
    ?? throw new InvalidOperationException("Set the isolated PostgreSQL connection.");
var target = new NpgsqlConnectionStringBuilder(connection);
if (target.Host is not ("127.0.0.1" or "localhost"))
{
    throw new InvalidOperationException("Use only a loopback test database.");
}

// Only this fixture binary can replace the trusted server time provider.
await RetailServerHost.RunAsync([], new FixtureClock(Path.GetFullPath(file)));

internal sealed class FixtureClock(string file) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.ParseExact(File.ReadAllText(file).Trim(), "O",
        CultureInfo.InvariantCulture, DateTimeStyles.None).ToUniversalTime();
}

using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Retail.Register;

/// <summary>One SQLite provider per cashier process. Plain fixtures remain the default.</summary>
public static class RegisterDatabase
{
    private static string? _key;
    private static bool _opened;
    private static readonly object Gate = new();

    public static bool EncryptionEnabled => _key is not null;

    // Call before any SQLite connection in the cashier process. The library must be
    // a trusted, tested SQLCipher build installed in an administrator-owned directory.
    public static void ConfigureFromEnvironment()
    {
        var keyFile = Environment.GetEnvironmentVariable("RETAIL_SQLITE_KEY_FILE");
        var library = Environment.GetEnvironmentVariable("RETAIL_SQLCIPHER_LIBRARY");
        var checksum = Environment.GetEnvironmentVariable("RETAIL_SQLCIPHER_SHA256");
        if (keyFile is null && library is null && checksum is null)
            return;

        lock (Gate)
        {
            if (_opened || !Path.IsPathFullyQualified(keyFile ?? "") ||
                !Path.IsPathFullyQualified(library ?? "") || checksum?.Length != 64 || !checksum.All(Uri.IsHexDigit))
                throw new InvalidOperationException("Для шифрования кассы нужны абсолютные пути к ключу и SQLCipher и контрольная сумма SHA-256.");

            var step = "ключ или права на файлы";
            try
            {
                if ((File.GetAttributes(keyFile!) & FileAttributes.ReparsePoint) != 0 ||
                    (File.GetAttributes(library!) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException();
                if (!OperatingSystem.IsWindows() &&
                    (File.GetUnixFileMode(keyFile!) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
                        UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
                    throw new InvalidOperationException();

                var rawKey = new byte[67];
                int count;
                using (var file = File.OpenRead(keyFile!))
                    count = file.ReadAtLeast(rawKey, rawKey.Length, throwOnEndOfStream: false);
                try
                {
                    if (count != 64 && !(count == 65 && rawKey[64] == (byte)'\n') &&
                        !(count == 66 && rawKey[64] == (byte)'\r' && rawKey[65] == (byte)'\n'))
                        throw new InvalidOperationException();
                    foreach (var b in rawKey.AsSpan(0, 64))
                        if (b is not (>= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f'))
                            throw new InvalidOperationException();

                    step = "контрольная сумма";
                    using (var file = File.OpenRead(library!))
                        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), Convert.FromHexString(checksum)))
                            throw new InvalidOperationException();

                    step = "загрузка библиотеки";
                    var native = NativeLibrary.Load(library!);
                    Assembly provider = typeof(SQLitePCL.SQLite3Provider_e_sqlite3).Assembly;
                    NativeLibrary.SetDllImportResolver(provider, (name, _, _) =>
                        name == "e_sqlite3" ? native : IntPtr.Zero);
                    var key = System.Text.Encoding.ASCII.GetString(rawKey, 0, 64);
                    using var verify = new SqliteConnection(Build(":memory:", 5));
                    step = "открытие тестовой базы";
                    verify.Open();
                    using var probe = verify.CreateCommand();
                    step = "версия SQLCipher";
                    probe.CommandText = "PRAGMA cipher_version;";
                    if (probe.ExecuteScalar() is not string version ||
                        !Version.TryParse(version.Split(' ')[0], out var parsed) ||
                        parsed.Major != 4 || parsed.Minor < 22)
                        throw new InvalidOperationException();
                    step = "временные таблицы в памяти";
                    probe.CommandText = "SELECT 1 FROM pragma_compile_options WHERE compile_options = 'TEMP_STORE=3';";
                    if (probe.ExecuteScalar() is not 1L)
                        throw new InvalidOperationException();
                    // Refuse the default sqlite engine before creating or reopening cashier files.
                    step = "проверка записи SQLCipher";
                    ApplyKey(verify, key);
                    probe.CommandText = "CREATE TABLE cipher_probe(id INTEGER PRIMARY KEY);";
                    probe.ExecuteNonQuery();
                    _key = key;
                    _opened = true;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(rawKey);
                }
            }
            catch (Exception problem) when (problem is
                IOException or UnauthorizedAccessException or InvalidOperationException or
                DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or
                TypeInitializationException or SqliteException)
            {
                // Do not leak a connection string, key, machine path or native logs to the UI.
                throw new InvalidOperationException($"Шифрование кассы не запущено. Этап: {step} ({problem.GetType().Name}).");
            }
        }
    }

    internal static string ConnectionString(string path, int timeout = 5)
    {
        lock (Gate)
        {
            _opened = true;
            return Build(path, timeout);
        }
    }

    /// <summary>Inspect an existing, exclusively stopped cashier database without creating WAL sidecars.
    /// The caller must hold the local maintenance lease and preflight all sidecars.</summary>
    public static SqliteConnection OpenReadOnly(string path)
    {
        SqliteConnection connection;
        lock (Gate)
        {
            _opened = true;
            // The caller holds the emulator lease and rejects all sidecars.
            // SQLite read-only WAL connections can still create -wal/-shm.
            var uri = new Uri(Path.GetFullPath(path)).AbsoluteUri + "?mode=ro&immutable=1";
            connection = new SqliteConnection(new SqliteConnectionStringBuilder(Build(uri, 2))
            {
                Mode = SqliteOpenMode.ReadOnly
            }.ToString());
        }

        try
        {
            Open(connection);
            using var guard = connection.CreateCommand();
            guard.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF;";
            guard.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal static void Open(SqliteConnection connection)
    {
        connection.Open();
        if (_key is { } key)
        {
            try
            {
                ApplyKey(connection, key);
            }
            catch
            {
                connection.Close();
                throw;
            }
        }
    }

    private static void ApplyKey(SqliteConnection connection, string key)
    {
        // Only the strictly validated 64 hex ASCII characters enter this pragma;
        // A uniformly random 32-byte key avoids recalculating a password KDF on
        // every scan. SQLite PRAGMA clauses do not accept parameters; do not log it.
        using var keyCommand = connection.CreateCommand();
        keyCommand.CommandText = $"PRAGMA key = \"x'{key}'\";";
        keyCommand.ExecuteNonQuery();
        keyCommand.CommandText = "PRAGMA cipher_compatibility = 4; PRAGMA cipher_plaintext_header_size = 0;";
        keyCommand.ExecuteNonQuery();
        keyCommand.CommandText = "SELECT count(*) FROM sqlite_schema;";
        keyCommand.ExecuteScalar(); // Forces decryption and refuses an incorrect key immediately.
    }

    private static string Build(string path, int timeout) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = path,
            DefaultTimeout = timeout,
            Pooling = false
        }.ToString();
}

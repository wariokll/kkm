using Microsoft.Data.Sqlite;

namespace Retail.Register.Desktop;

/// <summary>Headless, lease-bound inspection of one SQLCipher emulator. No fiscal calls or migrations.</summary>
internal static class CipherMaintenance
{
    private static readonly string[] Pending =
    [
        "pending_bonus_payment", "pending_card_sale", "pending_catalog",
        "pending_egais_return", "pending_egais_sale", "pending_marking_cash_sale"
    ];

    private const int ShiftOpen = 3;
    private const int PendingWork = 4;
    private const int Unknown = 5;
    private const int CipherRefused = 6;
    private const int MissingLease = 7;

    internal static int Readiness()
    {
        var data = StockWindow.RegisterDataPath();
        try
        {
            if (!RegisterMaintenance.OwnsEmulatorLease(data)
                || Exists(Path.Combine(data, "stock-poscenter.db"))
                || Exists(Path.Combine(data, "poscenter-fiscal.db")))
                return MissingLease;
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return MissingLease;
        }

        try
        {
            RegisterDatabase.ConfigureFromEnvironment();
            if (!RegisterDatabase.EncryptionEnabled) return CipherRefused;
        }
        catch (InvalidOperationException)
        {
            return CipherRefused;
        }

        try
        {
            var initial = DataSignature(data);
            using var stock = ReadDatabase(data, "stock-cache.db", StockCache.CurrentSchemaVersion);
            using var fiscal = ReadDatabase(data, "fiscal-emulator.db", 6);
            if (!ExistsQuery(fiscal, "SELECT 1 FROM fiscal_emulator_device WHERE singleton=1;"))
                return Unknown;
            if (ExistsQuery(fiscal, "SELECT 1 FROM fiscal_emulator_shift WHERE z_report IS NULL;"))
                return ShiftOpen;

            const string optionalCashIntent = "pending_cash_return_approval";
            var seen = new HashSet<string>(StringComparer.Ordinal);
            using (var query = stock.CreateCommand())
            {
                query.CommandText = "SELECT name FROM sqlite_schema WHERE type='table' AND name GLOB 'pending_*' ORDER BY name;";
                using var rows = query.ExecuteReader();
                while (rows.Read()) seen.Add(rows.GetString(0));
            }
            if (seen.Remove(optionalCashIntent) && ExistsQuery(stock, "SELECT 1 FROM pending_cash_return_approval LIMIT 1;"))
                return PendingWork;
            if (!seen.SetEquals(Pending)) return Unknown;
            foreach (var table in Pending)
                if (ExistsQuery(stock, $"SELECT 1 FROM {table} LIMIT 1;")) return PendingWork;

            foreach (var sql in new[]
            {
                "SELECT 1 FROM cash_egais_cancellation WHERE completed<>1;",
                "SELECT 1 FROM cash_marked_cancellation WHERE completed<>1;",
                "SELECT 1 FROM cash_egais_card_refund WHERE status IS NULL OR status NOT IN (1,2,3);",
                "SELECT 1 FROM held_basket WHERE status='held';",
                """
                SELECT 1 FROM cash_sale AS sale
                LEFT JOIN cash_sale_fiscal f ON f.receipt_id=sale.receipt_id
                WHERE (sale.journal_sequence IS NULL OR (f.receipt_id IS NOT NULL AND f.confirmation IS NULL))
                  AND NOT EXISTS (SELECT 1 FROM cash_egais_cancellation e WHERE e.receipt_id=sale.receipt_id AND completed=1)
                  AND NOT EXISTS (SELECT 1 FROM cash_marked_cancellation m WHERE m.receipt_id=sale.receipt_id AND completed=1)
                LIMIT 1;
                """
            })
                if (ExistsQuery(stock, sql)) return PendingWork;

            if (!AllReceiptsRecorded(stock, fiscal, "SELECT receipt_id FROM fiscal_emulator_sale;")) return Unknown;

            if (Exists(Path.Combine(data, "card-terminal-emulator.db")))
            {
                using var terminal = ReadDatabase(data, "card-terminal-emulator.db", 1);
                if (ExistsQuery(terminal, "SELECT 1 FROM terminal_payment WHERE status IS NULL OR status NOT IN (1,2,3);") ||
                    !AllReceiptsRecorded(stock, terminal, "SELECT DISTINCT receipt FROM terminal_payment WHERE status=1;"))
                    return Unknown;
            }
            else if (ExistsQuery(stock, """
                SELECT 1 FROM cash_sale WHERE json_extract(CAST(receipt AS TEXT),'$.TerminalOperationId') IS NOT NULL LIMIT 1;
                """))
            {
                return Unknown;
            }

            if (!initial.SequenceEqual(DataSignature(data))) return Unknown;
            Console.WriteLine($"retail-register-ready:sqlcipher:1:stock={StockCache.CurrentSchemaVersion}:fiscal=6:terminal=1");
            return 0;
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or
            InvalidDataException or InvalidOperationException or SqliteException or ArgumentException)
        {
            // SQLCipher exceptions, paths and local records must not leak via the child.
            return Unknown;
        }
    }

    private static List<(long Length, DateTime WriteUtc)> DataSignature(string data)
    {
        var result = new List<(long, DateTime)>();
        foreach (var name in new[] { "stock-cache.db", "fiscal-emulator.db", "card-terminal-emulator.db" })
        {
            var path = Path.Combine(data, name);
            if (new[] { "-wal", "-shm", "-journal" }.Any(suffix => Exists(path + suffix)))
                throw new InvalidDataException();
            if (!Exists(path))
            {
                if (name != "card-terminal-emulator.db") throw new InvalidDataException();
                result.Add((-1, default));
                continue;
            }
            var info = new FileInfo(path);
            if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException();
            result.Add((info.Length, info.LastWriteTimeUtc));
        }
        return result;
    }

    private static SqliteConnection ReadDatabase(string data, string file, int schema)
    {
        var path = Path.Combine(data, file);
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            new[] { "-wal", "-shm", "-journal" }.Any(suffix => Exists(path + suffix)))
            throw new InvalidDataException();
        using (var headerFile = File.OpenRead(path))
        {
            Span<byte> header = stackalloc byte[16];
            if (headerFile.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length ||
                header.SequenceEqual("SQLite format 3\0"u8))
                throw new InvalidDataException();
        }

        var connection = RegisterDatabase.OpenReadOnly(path);
        try
        {
            using var query = connection.CreateCommand();
            query.CommandText = "PRAGMA user_version;";
            if (query.ExecuteScalar() is not long version || version != schema) throw new InvalidDataException();
            query.CommandText = "PRAGMA quick_check(1);";
            if (query.ExecuteScalar() is not string result || result != "ok") throw new InvalidDataException();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
    }

    private static bool ExistsQuery(SqliteConnection db, string sql)
    {
        using var query = db.CreateCommand();
        query.CommandText = sql;
        return query.ExecuteScalar() is not null;
    }

    private static bool AllReceiptsRecorded(SqliteConnection stock, SqliteConnection journal, string sql)
    {
        using var list = journal.CreateCommand();
        list.CommandText = sql;
        using var rows = list.ExecuteReader();
        using var check = stock.CreateCommand();
        check.CommandText = "SELECT 1 FROM cash_sale WHERE receipt_id=$id;";
        var id = check.Parameters.Add("$id", SqliteType.Text);
        while (rows.Read())
        {
            id.Value = rows.GetString(0);
            if (check.ExecuteScalar() is null) return false;
        }
        return true;
    }
}

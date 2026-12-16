using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Retail.Register;

internal sealed record PoscenterOperation(Guid Id, string Kind, Guid ShiftId, byte[] Input, long Before, byte[]? Result);

internal sealed class PoscenterFiscalJournal(string path)
{
    private readonly string _path = Path.GetFullPath(path);

    public T Run<T>(Func<SqliteConnection, T> action, CancellationToken token)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToUpperInvariant()));
        using var gate = new Mutex(false, "retail-poscenter-" + Convert.ToHexString(digest));
        var acquired = false;
        try
        {
            try
            {
                while (!(acquired = gate.WaitOne(100)))
                {
                    token.ThrowIfCancellationRequested();
                }
            }
            catch (AbandonedMutexException)
            {
                // The intent was committed before the previous process could use the device.
                acquired = true;
            }
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = _path, DefaultTimeout = 5, Pooling = false
            }.ToString());
            connection.Open();
            using var setup = Command(connection, """
                PRAGMA synchronous = FULL;
                CREATE TABLE IF NOT EXISTS poscenter_device (singleton INTEGER PRIMARY KEY CHECK (singleton = 1), id TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS poscenter_operation (
                    sequence INTEGER PRIMARY KEY,
                    id TEXT NOT NULL UNIQUE,
                    kind TEXT NOT NULL,
                    shift_id TEXT NOT NULL,
                    input BLOB NOT NULL,
                    before INTEGER NOT NULL,
                    result BLOB
                );
                CREATE UNIQUE INDEX IF NOT EXISTS poscenter_one_pending
                    ON poscenter_operation ((1)) WHERE result IS NULL;
                CREATE INDEX IF NOT EXISTS poscenter_operations_in_shift ON poscenter_operation(shift_id, sequence);
                CREATE INDEX IF NOT EXISTS poscenter_returns_by_original
                    ON poscenter_operation(json_extract(CAST(input AS TEXT), '$.OriginalReceiptId'))
                    WHERE kind = 'receipt' AND result IS NOT NULL;
                """);
            setup.ExecuteNonQuery();
            return action(connection);
        }
        finally
        {
            if (acquired)
            {
                gate.ReleaseMutex();
            }
        }
    }

    public static void Bind(SqliteConnection connection, Guid deviceId)
    {
        using var read = Command(connection, "SELECT id FROM poscenter_device WHERE singleton = 1;");
        if (read.ExecuteScalar() is string previous)
        {
            if (previous != deviceId.ToString())
            {
                throw new PoscenterException("Фискальный накопитель изменился. Проверьте подключение и журнал ККТ.");
            }
            return;
        }
        using var insert = Command(connection, "INSERT INTO poscenter_device VALUES (1, $id);", ("$id", deviceId.ToString()));
        insert.ExecuteNonQuery();
    }

    public static bool BoundTo(SqliteConnection connection, Guid deviceId)
    {
        using var read = Command(connection, "SELECT id FROM poscenter_device WHERE singleton = 1;");
        return read.ExecuteScalar() is string previous && previous == deviceId.ToString();
    }

    public static PoscenterOperation? Find(SqliteConnection connection, Guid id, string kind) =>
        FindWith(connection, "id = $id AND kind = $kind", ("$id", id.ToString()), ("$kind", kind));

    public static PoscenterOperation? Pending(SqliteConnection connection) => FindWith(connection, "result IS NULL");

    public static PoscenterOperation? Latest(SqliteConnection connection, string kind) =>
        FindWith(connection, "kind = $kind AND result IS NOT NULL", ("$kind", kind));

    public static void Start(SqliteConnection connection, Guid id, string kind, Guid shift, byte[] input, long before)
    {
        using var insert = Command(connection, """
            INSERT INTO poscenter_operation (id, kind, shift_id, input, before) VALUES ($id, $kind, $shift, $input, $before);
            """, ("$id", id.ToString()), ("$kind", kind), ("$shift", shift.ToString()), ("$input", input), ("$before", before));
        insert.ExecuteNonQuery();
    }

    public static T Complete<T>(SqliteConnection connection, Guid id, T result)
    {
        using var update = Command(connection, "UPDATE poscenter_operation SET result = $result WHERE id = $id AND result IS NULL;",
            ("$id", id.ToString()), ("$result", JsonSerializer.SerializeToUtf8Bytes(result)));
        if (update.ExecuteNonQuery() != 1)
        {
            throw new InvalidDataException("A pending POScenter operation is missing.");
        }
        return result;
    }

    public static void ClearUncommittedReceipt(SqliteConnection connection, Guid id)
    {
        using var command = Command(connection, "DELETE FROM poscenter_operation WHERE id = $id AND kind = 'prepare' AND result IS NULL;",
            ("$id", id.ToString()));
        command.ExecuteNonQuery();
    }

    public static void MarkClosingReceipt(SqliteConnection connection, Guid id)
    {
        using var command = Command(connection, "UPDATE poscenter_operation SET kind = 'receipt' WHERE id = $id AND kind = 'prepare';",
            ("$id", id.ToString()));
        if (command.ExecuteNonQuery() != 1)
        {
            throw new InvalidDataException("The prepared POScenter receipt is missing.");
        }
    }

    public static void RecordMarkedCancellation(SqliteConnection connection, Guid id, Guid shift, long before)
    {
        using var command = Command(connection, """
            INSERT INTO poscenter_operation(id, kind, shift_id, input, before, result)
            VALUES ($id, 'marked_cancelled', $shift, X'', $before, X'01')
            ON CONFLICT(id) DO UPDATE SET kind = excluded.kind, result = excluded.result
                WHERE poscenter_operation.result IS NULL AND poscenter_operation.kind IN ('prepare', 'receipt');
            """, ("$id", id.ToString()), ("$shift", shift.ToString()), ("$before", before));
        if (command.ExecuteNonQuery() != 1)
        {
            throw new InvalidDataException("A fiscal operation already exists for the cancelled receipt.");
        }
    }

    public static List<T> InShift<T>(SqliteConnection connection, Guid shift, string kind, bool readInput)
    {
        using var read = Command(connection, """
            SELECT input, result FROM poscenter_operation WHERE shift_id = $id AND kind = $kind AND result IS NOT NULL ORDER BY sequence;
            """, ("$id", shift.ToString()), ("$kind", kind));
        using var rows = read.ExecuteReader();
        var items = new List<T>();
        while (rows.Read())
        {
            items.Add(Read<T>(rows.GetFieldValue<byte[]>(readInput ? 0 : 1)));
        }
        return items;
    }

    public static T Read<T>(byte[] value) =>
        JsonSerializer.Deserialize<T>(value) ?? throw new InvalidDataException("A saved POScenter operation is unreadable.");

    public static List<CashReceipt> CompletedReturns(SqliteConnection connection, Guid original)
    {
        using var query = Command(connection, """
            SELECT input FROM poscenter_operation WHERE kind = 'receipt' AND result IS NOT NULL
                AND json_extract(CAST(input AS TEXT), '$.OriginalReceiptId') = $id;
            """, ("$id", original.ToString()));
        using var rows = query.ExecuteReader();
        var receipts = new List<CashReceipt>();
        while (rows.Read())
        {
            receipts.Add(Read<CashReceipt>(rows.GetFieldValue<byte[]>(0)));
        }
        return receipts;
    }

    private static PoscenterOperation? FindWith(SqliteConnection connection, string predicate, params (string Name, object Value)[] parameters)
    {
        using var query = Command(connection, $"""
            SELECT id, kind, shift_id, input, before, result FROM poscenter_operation
            WHERE {predicate} ORDER BY sequence DESC LIMIT 1;
            """, parameters);
        using var row = query.ExecuteReader();
        return row.Read() ? new PoscenterOperation(Guid.Parse(row.GetString(0)), row.GetString(1), Guid.Parse(row.GetString(2)),
            row.GetFieldValue<byte[]>(3), row.GetInt64(4), row.IsDBNull(5) ? null : row.GetFieldValue<byte[]>(5)) : null;
    }

    private static SqliteCommand Command(SqliteConnection connection, string statement, params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = statement;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
        return command;
    }
}

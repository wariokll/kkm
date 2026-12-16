using Microsoft.Data.Sqlite;

namespace Retail.Register;

public sealed record CardPaymentRequest(Guid OperationId, Guid ReceiptId, Guid RegisterId, long AmountKopecks,
    Guid? OriginalOperationId = null);

public enum CardPaymentStatus { Approved = 1, Declined, Cancelled }

public sealed record CardPaymentResult(CardPaymentRequest Request, CardPaymentStatus Status);

public interface ICardTerminal
{
    // The operation ID is reusable only with identical details. An original operation ID identifies a refund.
    Task<CardPaymentResult> PayAsync(CardPaymentRequest request, CancellationToken token);
    Task<CardPaymentResult?> FindAsync(CardPaymentRequest request, CancellationToken token);
    // Cancellation must return an existing approval and prevent later execution of an unprocessed operation.
    Task<CardPaymentResult> CancelAsync(CardPaymentRequest request, CancellationToken token);
}

public sealed class CardTerminalEmulator(string databasePath, bool declinePayments = false) : ICardTerminal
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = databasePath, DefaultTimeout = 5, Pooling = false
    }.ToString();

    public Task<CardPaymentResult> PayAsync(CardPaymentRequest request, CancellationToken token) =>
        Task.Run(() => Execute(request, declinePayments ? CardPaymentStatus.Declined : CardPaymentStatus.Approved, token)!, token);

    public Task<CardPaymentResult?> FindAsync(CardPaymentRequest request, CancellationToken token) =>
        Task.Run(() => Execute(request, null, token), token);

    public Task<CardPaymentResult> CancelAsync(CardPaymentRequest request, CancellationToken token) =>
        Task.Run(() => Execute(request, CardPaymentStatus.Cancelled, token)!, token);

    private CardPaymentResult? Execute(CardPaymentRequest request, CardPaymentStatus? newStatus, CancellationToken token)
    {
        if (request.OperationId == Guid.Empty || request.ReceiptId == Guid.Empty || request.RegisterId == Guid.Empty
            || request.AmountKopecks < 0 || request.OriginalOperationId is null && request.AmountKopecks == 0
            || request.OriginalOperationId == request.OperationId)
        {
            throw new ArgumentException("A terminal operation requires valid identifiers and a positive amount.");
        }

        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var settings = connection.CreateCommand();
        settings.CommandText = "PRAGMA synchronous=FULL;";
        settings.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS terminal_payment (
                id TEXT PRIMARY KEY NOT NULL, receipt TEXT NOT NULL, register_id TEXT NOT NULL,
                amount INTEGER NOT NULL, status INTEGER NOT NULL
            );
            """;
        command.ExecuteNonQuery();
        command.CommandText = "PRAGMA user_version;";
        if ((long)command.ExecuteScalar()! < 1)
        {
            command.CommandText = """
                ALTER TABLE terminal_payment ADD COLUMN original_operation_id TEXT REFERENCES terminal_payment(id);
                CREATE INDEX terminal_payment_original ON terminal_payment(original_operation_id) WHERE status = 1;
                PRAGMA user_version = 1;
                """;
            command.ExecuteNonQuery();
        }
        command.Parameters.AddWithValue("$id", request.OperationId.ToString());
        command.Parameters.AddWithValue("$receipt", request.ReceiptId.ToString());
        command.Parameters.AddWithValue("$register", request.RegisterId.ToString());
        command.Parameters.AddWithValue("$amount", request.AmountKopecks);
        command.Parameters.AddWithValue("$original", (object?)request.OriginalOperationId?.ToString() ?? DBNull.Value);
        if (newStatus is { } status)
        {
            if (request.OriginalOperationId.HasValue && status == CardPaymentStatus.Approved)
            {
                command.CommandText = """
                    SELECT 1 FROM terminal_payment AS sale
                    WHERE sale.id = $original AND sale.register_id = $register AND sale.status = 1
                        AND sale.original_operation_id IS NULL
                        AND sale.amount - COALESCE((SELECT sum(refund.amount) FROM terminal_payment AS refund
                            WHERE refund.original_operation_id = sale.id AND refund.status = 1 AND refund.id <> $id), 0) >= $amount;
                    """;
                if (command.ExecuteScalar() is null)
                {
                    status = CardPaymentStatus.Declined;
                }
            }
            command.CommandText = """
                INSERT INTO terminal_payment(id, receipt, register_id, amount, status, original_operation_id)
                VALUES ($id, $receipt, $register, $amount, $status, $original)
                ON CONFLICT(id) DO NOTHING;
                """;
            command.Parameters.AddWithValue("$status", (int)status);
            command.ExecuteNonQuery();
        }

        command.CommandText = "SELECT receipt, register_id, amount, status, original_operation_id FROM terminal_payment WHERE id = $id;";
        CardPaymentResult? result = null;
        using (var row = command.ExecuteReader())
        {
            if (row.Read())
            {
                if (row.GetString(0) != request.ReceiptId.ToString() || row.GetString(1) != request.RegisterId.ToString()
                    || row.GetInt64(2) != request.AmountKopecks
                    || (row.IsDBNull(4) ? null : row.GetString(4)) != request.OriginalOperationId?.ToString())
                {
                    throw new InvalidDataException("This terminal operation has different payment details.");
                }

                result = new CardPaymentResult(request, (CardPaymentStatus)row.GetInt32(3));
            }
        }
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        return result;
    }
}

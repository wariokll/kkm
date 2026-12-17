using Grpc.Core;
using Microsoft.Data.Sqlite;
using Retail.Access.V1;

namespace Retail.Register;

public enum QueuedReceiptKind { Sale, Return }
public enum QueuedReceiptStage { AwaitingFiscalConfirmation, AwaitingServer, NeedsReview }
public enum QueuedReceiptReason
{
    None, FiscalConfirmationMissing, IntegrityCheckFailed, AccessDenied, DataRejected, Conflict, SourceMissing, OtherRejection
}

public sealed record QueuedReceiptSummary(Guid ReceiptId, QueuedReceiptKind Kind, QueuedReceiptStage Stage,
    DateTimeOffset? CreatedAt, QueuedReceiptReason Reason);

public sealed record ReceiptQueuePage(IReadOnlyList<QueuedReceiptSummary> OwnReceipts, long? Next,
    int OtherRejectedCount, bool OtherRejectedIsLowerBound);

public sealed partial class StockCache
{
    public const int ReceiptQueuePageSize = 12;
    private const int QueueScanLimit = 128;
    private const int AggregateScanLimit = 100;

    /// <summary>A bounded, local projection. Never deserializes a receipt or originates a sync.</summary>
    public ReceiptQueuePage ReadReceiptQueuePage(string server, User cashier, long afterSequence = 0,
        CancellationToken cancellationToken = default)
    {
        if (!cashier.Roles.Contains("cashier") || string.IsNullOrEmpty(cashier.Id) || string.IsNullOrEmpty(server))
            throw new UnauthorizedAccessException("Only a signed-in cashier can read the register receipt queue.");
        ArgumentOutOfRangeException.ThrowIfNegative(afterSequence);
        cancellationToken.ThrowIfCancellationRequested();

        var own = new List<QueuedReceiptSummary>(ReceiptQueuePageSize);
        long? next = null;
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder(_connectionString)
        {
            Mode = SqliteOpenMode.ReadOnly,
            DefaultTimeout = 1
        }.ToString());
        RegisterDatabase.Open(connection);
        using var transaction = connection.BeginTransaction(deferred: true);

        // Fetch a fixed batch from the existing cashier-specific pending index first.
        // Cancellation lookups are by primary key, and there is no OFFSET or payload extraction.
        using (var query = CashSaleCommand(connection, transaction, """
            WITH scanned AS MATERIALIZED (
                SELECT sequence, receipt_id, return_of IS NOT NULL AS is_return,
                    queue_created_at_utc_ms, last_rejection
                FROM cash_sale INDEXED BY cash_sale_pending
                WHERE server = $server AND cashier_id = $cashier AND journal_sequence IS NULL
                    AND sequence > $after ORDER BY sequence LIMIT $scan
            )
            SELECT s.sequence, s.receipt_id, s.is_return, s.queue_created_at_utc_ms,
                f.receipt_id IS NOT NULL AND f.confirmation IS NULL, s.last_rejection,
                (e.receipt_id IS NOT NULL OR m.receipt_id IS NOT NULL) AS cancelled
            FROM scanned AS s
            LEFT JOIN cash_sale_fiscal f ON f.receipt_id = s.receipt_id
            LEFT JOIN cash_egais_cancellation e ON e.receipt_id = s.receipt_id
            LEFT JOIN cash_marked_cancellation m ON m.receipt_id = s.receipt_id
            ORDER BY s.sequence;
            """, ("$server", server), ("$cashier", cashier.Id), ("$after", afterSequence), ("$scan", QueueScanLimit + 1)))
        using (var rows = query.ExecuteReader())
        {
            var inspected = 0;
            var resumeAfter = afterSequence;
            while (rows.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var cancelled = rows.GetBoolean(6);
                if (inspected == QueueScanLimit || !cancelled && own.Count == ReceiptQueuePageSize)
                {
                    next = resumeAfter;
                    break;
                }
                inspected++;
                resumeAfter = rows.GetInt64(0);
                if (cancelled || !Guid.TryParseExact(rows.GetString(1), "D", out var receiptId) || receiptId == Guid.Empty)
                    continue;

                var reason = rows.GetBoolean(4) ? QueuedReceiptReason.FiscalConfirmationMissing
                    : rows.IsDBNull(5) ? QueuedReceiptReason.None : ProjectQueueRejection(rows.GetInt64(5));
                var stage = reason switch
                {
                    QueuedReceiptReason.FiscalConfirmationMissing => QueuedReceiptStage.AwaitingFiscalConfirmation,
                    QueuedReceiptReason.None => QueuedReceiptStage.AwaitingServer,
                    _ => QueuedReceiptStage.NeedsReview
                };
                own.Add(new QueuedReceiptSummary(receiptId, rows.GetBoolean(2) ? QueuedReceiptKind.Return : QueuedReceiptKind.Sale,
                    stage, SafeQueueTimestamp(rows.IsDBNull(3) ? null : rows.GetInt64(3)), reason));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        // Other cashiers' ids and receipt metadata never leave SQLite, even for an administrator
        // operating in the cashier role. A bound on the candidate count also caps cancellation joins.
        using var summary = CashSaleCommand(connection, transaction, """
            WITH earlier AS MATERIALIZED (
                SELECT receipt_id FROM cash_sale INDEXED BY cash_queue_rejected
                WHERE server = $server AND cashier_id < $cashier
                    AND journal_sequence IS NULL AND last_rejection IS NOT NULL
                ORDER BY cashier_id, sequence LIMIT $scan
            ), later AS MATERIALIZED (
                SELECT receipt_id FROM cash_sale INDEXED BY cash_queue_rejected
                WHERE server = $server AND cashier_id > $cashier
                    AND journal_sequence IS NULL AND last_rejection IS NOT NULL
                ORDER BY cashier_id, sequence LIMIT $scan
            ), scanned AS MATERIALIZED (
                SELECT receipt_id FROM earlier UNION ALL SELECT receipt_id FROM later LIMIT $scan
            )
            SELECT COUNT(*), COUNT(CASE WHEN e.receipt_id IS NULL AND m.receipt_id IS NULL THEN 1 END)
            FROM scanned AS s
            LEFT JOIN cash_egais_cancellation e ON e.receipt_id = s.receipt_id
            LEFT JOIN cash_marked_cancellation m ON m.receipt_id = s.receipt_id;
            """, ("$server", server), ("$cashier", cashier.Id), ("$scan", AggregateScanLimit + 1));
        using var counts = summary.ExecuteReader();
        counts.Read(); // Aggregation yields one row even for an empty queue.
        var lowerBound = counts.GetInt64(0) > AggregateScanLimit;
        var otherCount = (int)Math.Min(counts.GetInt64(1), AggregateScanLimit);
        cancellationToken.ThrowIfCancellationRequested();
        return new ReceiptQueuePage(own.AsReadOnly(), next, otherCount, lowerBound);
    }

    private static DateTimeOffset? SafeQueueTimestamp(long? value) =>
        value is >= -62135596800000 and <= 253402300799999
            ? DateTimeOffset.FromUnixTimeMilliseconds(value.Value) : null;

    private static QueuedReceiptReason ProjectQueueRejection(long rejection) => rejection switch
    {
        (long)StatusCode.DataLoss => QueuedReceiptReason.IntegrityCheckFailed,
        (long)StatusCode.PermissionDenied or (long)StatusCode.Unauthenticated => QueuedReceiptReason.AccessDenied,
        (long)StatusCode.InvalidArgument or (long)StatusCode.FailedPrecondition => QueuedReceiptReason.DataRejected,
        (long)StatusCode.AlreadyExists or (long)StatusCode.Aborted => QueuedReceiptReason.Conflict,
        (long)StatusCode.NotFound => QueuedReceiptReason.SourceMissing,
        _ => QueuedReceiptReason.OtherRejection
    };
}

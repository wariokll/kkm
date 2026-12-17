using System.Data;
using System.Globalization;
using Grpc.Core;
using Retail.Integrations.V1;
using static Retail.Server.Integrations.IntegrationStore;

namespace Retail.Server.Integrations;

internal sealed partial class IntegrationService
{
    public override Task<ListIntegrationOperationsReply> ListOperations(ListIntegrationOperationsRequest request,
        ServerCallContext context)
    {
        var from = RequiredDate(request.FromDate);
        var through = RequiredDate(request.ThroughDate);
        if (through < from || through.DayNumber - from.DayNumber > 30 ||
            request.Adapter.Length != 0 && !IsCode(request.Adapter) ||
            request.Operation.Length != 0 && !IsCode(request.Operation) ||
            request.PageSize is < 0 or > 200)
        {
            throw Failure(StatusCode.InvalidArgument, "Invalid exchange queue filter (maximum 31 days and 200 rows).");
        }

        var statuses = request.Statuses.Count == 0
            ? [ExchangeStatus.Queued, ExchangeStatus.Running, ExchangeStatus.NeedsReview]
            : request.Statuses.ToArray();
        if (statuses.Length > 5 || statuses.Distinct().Count() != statuses.Length ||
            statuses.Any(status => status is < ExchangeStatus.Queued or > ExchangeStatus.NeedsReview))
        {
            throw Failure(StatusCode.InvalidArgument, "Invalid or duplicate queue status.");
        }

        DateTime? cutoff = null;
        if (request.AfterPosition == 0 && request.SnapshotMaxPosition == 0 && request.SnapshotUtc.Length == 0)
        {
            // First page: the database supplies both bounds.
        }
        else if (request.AfterPosition > 0 && request.AfterPosition <= request.SnapshotMaxPosition &&
            DateTime.TryParseExact(request.SnapshotUtc, "O", CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var parsed) && parsed.Kind == DateTimeKind.Utc)
        {
            cutoff = parsed;
        }
        else
        {
            throw Failure(StatusCode.InvalidArgument, "Reuse the queue snapshot and cursor from the preceding page.");
        }

        return store.ListOperationsAsync(from, through, request.Adapter, request.Operation,
            Array.ConvertAll(statuses, status => (int)status), request.PageSize == 0 ? 100 : request.PageSize,
            cutoff, request.SnapshotMaxPosition, request.AfterPosition, context.CancellationToken);
    }
}

internal sealed partial class IntegrationStore
{
    // Do not export arbitrary adapter text, payloads, result/reference bytes or actor identities.
    private static string QueueCode(string code) => code switch
    {
        "" => "",
        "queued" or "attempt-started" or "attempt-interrupted" or "attempts-exhausted" or
        "operation-unavailable" or "secret-unavailable" or "invalid-adapter-result" or "adapter-outcome-unknown" or
        "emulator-unavailable" or "emulator-accepted" or "emulator-reconciled" or "emulator-rejected" or "secret-available" or
        "gis-mt-accepted" or "gis-mt-rejected" => code,
        _ => "other"
    };

    internal async Task<ListIntegrationOperationsReply> ListOperationsAsync(DateOnly from, DateOnly through,
        string adapter, string operation, int[] statuses, int pageSize, DateTime? cutoff, long highPosition,
        long after, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await using (var readOnly = Command(connection, transaction, "SET TRANSACTION READ ONLY"))
            await readOnly.ExecuteNonQueryAsync(token);

        await using (var boundary = Command(connection, transaction, """
            SELECT statement_timestamp(), coalesce((SELECT max(position) FROM integration_exchange_history), 0)
            """))
        await using (var bounds = await boundary.ExecuteReaderAsync(token))
        {
            await bounds.ReadAsync(token);
            var utc = bounds.GetDateTime(0);
            var max = bounds.GetInt64(1);
            if (cutoff is null)
            {
                cutoff = utc;
                highPosition = max;
            }
            else if (cutoff > utc || highPosition > max)
            {
                throw Failure(StatusCode.InvalidArgument, "Queue snapshot is newer than the available history.");
            }
        }

        var reply = new ListIntegrationOperationsReply
        {
            SnapshotUtc = cutoff.Value.ToString("O", CultureInfo.InvariantCulture),
            SnapshotMaxPosition = highPosition
        };
        // Creation time/position are journal fields, not mutable retry/lease metadata.
        // Status and attempts are current within each read transaction; this is not time travel.
        await using var query = Command(connection, transaction, """
            SELECT h.position, h.occurred_at, e.id, e.adapter, e.operation, e.business_date, e.status, e.attempts, e.code
            FROM integration_exchange_history h JOIN integration_exchange e ON e.id = h.exchange_id
            WHERE h.attempt = 0 AND h.status = 1 AND h.code = 'queued'
                AND h.position > $1 AND h.position <= $2 AND h.occurred_at <= $3
                AND e.business_date BETWEEN $4 AND $5
                AND ($6 = '' OR e.adapter = $6) AND ($7 = '' OR e.operation = $7)
                AND e.status = ANY($8)
            ORDER BY h.position LIMIT $9
            """, after, highPosition, cutoff.Value, from, through, adapter, operation, statuses, pageSize + 1);
        await using var rows = await query.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            if (reply.Entries.Count == pageSize)
            {
                reply.NextAfterPosition = reply.Entries[^1].EnqueuePosition;
                break;
            }
            reply.Entries.Add(new IntegrationQueueEntry
            {
                EnqueuePosition = rows.GetInt64(0),
                EnqueuedAtUtc = rows.GetDateTime(1).ToString("O", CultureInfo.InvariantCulture),
                Id = rows.GetGuid(2).ToString(),
                Adapter = rows.GetString(3), Operation = rows.GetString(4),
                BusinessDate = FormatDate(rows.GetFieldValue<DateOnly>(5)),
                Status = (ExchangeStatus)rows.GetInt32(6), Attempts = rows.GetInt32(7),
                Code = QueueCode(rows.GetString(8))
            });
        }
        return reply;
    }
}

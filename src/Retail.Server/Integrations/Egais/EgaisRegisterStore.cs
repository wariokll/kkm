using System.Globalization;
using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using Npgsql;
using Retail.Egais.V1;
using Retail.Integrations.V1;
using static Retail.Server.Integrations.IntegrationStore;

namespace Retail.Server.Integrations.Egais;

internal sealed record RegisterDispatch(bool Send, Guid? Transport);

internal sealed partial class EgaisInboxStore
{
    private static async Task InitializeRegistersAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var schema = Command(connection, transaction, """
            CREATE TABLE IF NOT EXISTS egais_register_query (
                id uuid PRIMARY KEY REFERENCES integration_exchange(id),
                connection text NOT NULL,
                participant text NOT NULL,
                warehouse_ids uuid[] NOT NULL,
                dispatched_at timestamptz,
                transport_id uuid,
                UNIQUE(connection, participant, transport_id)
            );
            CREATE INDEX IF NOT EXISTS egais_register_query_participant ON egais_register_query(participant, dispatched_at);
            CREATE TABLE IF NOT EXISTS egais_register_evidence (
                query_id uuid NOT NULL REFERENCES egais_register_query(id),
                digest bytea NOT NULL,
                position bigint GENERATED ALWAYS AS IDENTITY,
                raw_xml bytea NOT NULL,
                result_code text NOT NULL,
                projection bytea,
                observed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
                PRIMARY KEY(query_id, digest)
            );
            """);
        await schema.ExecuteNonQueryAsync();
    }

    public async Task<RequestEgaisRegisterBalanceReply> RequestRegisterAsync(UtmConnection source, Guid id, Guid actor,
        DateOnly businessDate, Guid[] warehouses, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockRegisterAsync(connection, transaction, source, token);
        var queued = await EnqueueRegisterAsync(connection, transaction, source, id, actor, businessDate, warehouses, token);

        if (!queued.Duplicate)
        {
            await inventoryReceipts.CheckWarehousesAsync(transaction, warehouses, token);
            if (await RegisterCooldownAsync(connection, transaction, source, token) is not null)
            {
                throw Failure(StatusCode.ResourceExhausted, "A register query for this participant is queued or was sent within the last hour.");
            }
            await InsertRegisterAsync(connection, transaction, source, id, warehouses, null, token);
        }
        var balance = await ReadRegisterAsync(connection, transaction, source, id, actor, mayReadOther: false, 0, 0, token);
        await transaction.CommitAsync(token);
        return new RequestEgaisRegisterBalanceReply { Balance = balance, Duplicate = queued.Duplicate };
    }

    private Task<EnqueueIntegrationReply> EnqueueRegisterAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UtmConnection source,
        Guid id, Guid actor, DateOnly businessDate, Guid[] warehouses, CancellationToken token)
    {
        var command = new UtmRegisterCommand { Connection = source.Name, ParticipantId = source.ParticipantId };
        command.WarehouseIds.AddRange(warehouses.Select(warehouse => warehouse.ToString()));
        return exchange.EnqueueAsync(connection, transaction, id, actor, businessDate, new EnqueueIntegrationRequest
        {
            Adapter = UtmInboxAdapter.AdapterName, Operation = UtmInboxAdapter.QueryRegisterOperation,
            BusinessDate = businessDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Payload = command.ToByteString()
        }, operationAvailable: true, token);
    }

    private static async Task<DateTime?> RegisterCooldownAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        UtmConnection source, CancellationToken token)
    {
        await using var recent = Command(connection, transaction, """
            SELECT max(COALESCE(q.dispatched_at + interval '1 hour', clock_timestamp() + interval '5 seconds'))
            FROM egais_register_query q JOIN integration_exchange e ON e.id = q.id
            WHERE q.participant = $1 AND (q.dispatched_at > clock_timestamp() - interval '1 hour'
                OR (q.dispatched_at IS NULL AND e.status IN (1, 2)));
            """, source.ParticipantId);
        return await recent.ExecuteScalarAsync(token) is DateTime until ? until : null;
    }

    private static async Task InsertRegisterAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UtmConnection source,
        Guid id, Guid[] warehouses, Guid? scheduleId, CancellationToken token)
    {
        await using var insert = Command(connection, transaction, """
            INSERT INTO egais_register_query(id, connection, participant, warehouse_ids, schedule_id)
            VALUES ($1, $2, $3, $4, NULLIF($5, '')::uuid);
            """, id, source.Name, source.ParticipantId, warehouses, scheduleId?.ToString() ?? "");
        await insert.ExecuteNonQueryAsync(token);
    }

    public async Task<EgaisRegisterBalance> GetRegisterAsync(UtmConnection source, Guid id, Guid actor, bool mayReadOther,
        int offset, int pageSize, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await ReadRegisterAsync(connection, null, source, id, actor, mayReadOther, offset, pageSize, token);
    }

    private static async Task<EgaisRegisterBalance> ReadRegisterAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        UtmConnection source, Guid id, Guid actor, bool mayReadOther, int offset, int pageSize, CancellationToken token)
    {
        await using var query = Command(connection, transaction, """
            SELECT e.requested_by, q.warehouse_ids, q.transport_id, q.dispatched_at, e.status, e.code,
                first.result_code, first.projection, first.observed_at, first.evidence_count, q.schedule_id IS NOT NULL
            FROM egais_register_query q JOIN integration_exchange e ON e.id = q.id
            LEFT JOIN LATERAL (
                SELECT result_code, projection, observed_at, count(*) OVER () AS evidence_count
                FROM egais_register_evidence WHERE query_id = q.id ORDER BY position LIMIT 1
            ) first ON true
            WHERE q.connection = $1 AND q.participant = $2 AND q.id = $3;
            """, source.Name, source.ParticipantId, id);
        await using var row = await query.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
        {
            throw Failure(StatusCode.NotFound, "The register query does not exist.");
        }
        var requester = row.GetGuid(0);
        var scheduled = row.GetBoolean(10);
        if (!mayReadOther && !scheduled && requester != actor)
        {
            throw Failure(StatusCode.PermissionDenied, "The register query belongs to another employee.");
        }
        var result = new EgaisRegisterBalance { Id = id.ToString(), RequestedBy = requester.ToString(), NextOffset = offset, Scheduled = scheduled };
        result.WarehouseIds.AddRange(row.GetFieldValue<Guid[]>(1).Select(warehouse => warehouse.ToString()));
        if (!row.IsDBNull(2))
        {
            result.TransportId = row.GetGuid(2).ToString();
        }

        var exchangeStatus = (ExchangeStatus)row.GetInt32(4);
        if (!row.IsDBNull(6))
        {
            if (row.GetInt64(9) > 1)
            {
                result.Status = EgaisRegisterStatus.NeedsReview;
                result.StatusCode = "register-reply-conflict";
                return result;
            }
            result.StatusCode = row.GetString(6);
            if (row.IsDBNull(7))
            {
                result.Status = result.StatusCode == "utm-register-rejected" ? EgaisRegisterStatus.Rejected : EgaisRegisterStatus.NeedsReview;
                return result;
            }
            var report = UtmRegisterComparison.Parser.ParseFrom(row.GetFieldValue<byte[]>(7));
            result.Status = EgaisRegisterStatus.Ready;
            result.EgaisBalanceAt = report.EgaisBalanceAt;
            result.ComparedAtUtc = row.GetDateTime(8).ToString("O", CultureInfo.InvariantCulture);
            result.LineCount = report.Lines.Count;
            result.Lines.AddRange(report.Lines.Skip(offset).Take(pageSize));
            result.NextOffset += result.Lines.Count;
            result.HasMore = result.NextOffset < result.LineCount;
            return result;
        }

        if (result.TransportId.Length != 0)
        {
            var expired = !row.IsDBNull(3) && row.GetDateTime(3) <= DateTime.UtcNow.AddHours(-1);
            result.Status = expired ? EgaisRegisterStatus.NeedsReview : EgaisRegisterStatus.AwaitingReply;
            result.StatusCode = expired ? "utm-register-reply-overdue" : "utm-register-submitted";
            return result;
        }
        result.Status = exchangeStatus switch
        {
            ExchangeStatus.Rejected => EgaisRegisterStatus.Rejected,
            ExchangeStatus.NeedsReview => EgaisRegisterStatus.NeedsReview,
            _ => EgaisRegisterStatus.Queued
        };
        result.StatusCode = row.GetString(5);
        return result;
    }

    public async Task<RegisterDispatch?> PrepareRegisterAsync(UtmConnection source, Guid id, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockRegisterAsync(connection, transaction, source, token);
        await using var update = Command(connection, transaction, """
            UPDATE egais_register_query SET dispatched_at = clock_timestamp()
            WHERE connection = $1 AND participant = $2 AND id = $3 AND dispatched_at IS NULL;
            """, source.Name, source.ParticipantId, id);
        if (await update.ExecuteNonQueryAsync(token) == 1)
        {
            await transaction.CommitAsync(token);
            return new RegisterDispatch(true, null);
        }
        await using var read = Command(connection, transaction, """
            SELECT transport_id FROM egais_register_query WHERE connection = $1 AND participant = $2 AND id = $3;
            """, source.Name, source.ParticipantId, id);
        return await read.ExecuteScalarAsync(token) switch
        {
            Guid transport => new RegisterDispatch(false, transport),
            DBNull => new RegisterDispatch(false, null),
            _ => null
        };
    }

    public async Task<bool> RecordRegisterTransportAsync(UtmConnection source, Guid id, Guid transport, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockRegisterAsync(connection, transaction, source, token);
        await using var update = Command(connection, transaction, """
            UPDATE egais_register_query q SET transport_id = $4
            WHERE q.connection = $1 AND q.participant = $2 AND q.id = $3 AND q.transport_id IS NULL
                AND NOT EXISTS (SELECT 1 FROM egais_register_query peer
                    WHERE peer.connection = $1 AND peer.participant = $2 AND peer.transport_id = $4);
            """, source.Name, source.ParticipantId, id, transport);
        var recorded = await update.ExecuteNonQueryAsync(token) == 1;
        await transaction.CommitAsync(token);
        return recorded;
    }

    public async Task<bool> ApplyRegisterEvidenceAsync(UtmConnection source, Guid? replyId, byte[] rawXml, UtmRegisterReply? reply,
        string problem, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockRegisterAsync(connection, transaction, source, token);
        await using var lookup = replyId is { } transport
            ? Command(connection, transaction, """
                SELECT id, warehouse_ids FROM egais_register_query WHERE connection = $1 AND participant = $2 AND transport_id = $3;
                """, source.Name, source.ParticipantId, transport)
            : Command(connection, transaction, """
                SELECT q.id, q.warehouse_ids FROM egais_register_query q
                WHERE q.connection = $1 AND q.participant = $2
                    AND q.dispatched_at <= $3 + interval '1 second' AND q.dispatched_at > $3 - interval '1 hour'
                    AND $3 <= clock_timestamp() + interval '1 minute'
                    AND NOT EXISTS (SELECT 1 FROM egais_register_evidence a WHERE a.query_id = q.id)
                LIMIT 2;
                """, source.Name, source.ParticipantId, reply!.ReportedAtUtc);
        Guid id;
        Guid[] warehouses;
        await using (var row = await lookup.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token))
            {
                return false;
            }
            id = row.GetGuid(0);
            warehouses = row.GetFieldValue<Guid[]>(1);
            if (await row.ReadAsync(token))
            {
                return false;
            }
        }
        var digest = SHA256.HashData(rawXml);
        await using var known = Command(connection, transaction, """
            SELECT EXISTS(SELECT 1 FROM egais_register_evidence WHERE query_id = $1 AND digest = $2),
                   EXISTS(SELECT 1 FROM egais_register_evidence WHERE query_id = $1);
            """, id, digest);
        bool hasPrevious;
        await using (var row = await known.ExecuteReaderAsync(token))
        {
            await row.ReadAsync(token);
            if (row.GetBoolean(0))
            {
                return false;
            }
            hasPrevious = row.GetBoolean(1);
        }
        var projection = reply is null || hasPrevious ? []
            : (await CompareRegisterAsync(connection, transaction, warehouses, reply, token)).ToByteArray();
        await using var insert = Command(connection, transaction, """
            INSERT INTO egais_register_evidence(query_id, digest, raw_xml, result_code, projection)
            VALUES ($1, $2, $3, $4, NULLIF($5, ''::bytea));
            """, id, digest, rawXml, problem.Length == 0 ? "register-compared" : problem, projection);
        await insert.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
        return true;
    }

    private static async Task LockRegisterAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UtmConnection source,
        CancellationToken token)
    {
        await using var gate = Command(connection, transaction, "SELECT pg_advisory_xact_lock(18752, hashtext($1));", source.ParticipantId);
        await gate.ExecuteNonQueryAsync(token);
    }
}

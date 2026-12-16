using System.Globalization;
using Grpc.Core;
using Npgsql;
using Retail.Egais.V1;
using static Retail.Server.Integrations.IntegrationStore;

namespace Retail.Server.Integrations.Egais;

internal sealed record RegisterPoll(Guid QueryId, string Connection, Guid? Transport, int Offset, DateTime ClaimUntil);

internal sealed partial class EgaisInboxStore
{
    private static async Task InitializeRegisterSchedulesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var schema = Command(connection, transaction, """
            CREATE TABLE IF NOT EXISTS egais_register_schedule (
                id uuid PRIMARY KEY,
                connection text NOT NULL,
                participant text NOT NULL,
                enabled boolean NOT NULL,
                interval_minutes integer NOT NULL CHECK (interval_minutes >= 60),
                warehouse_ids uuid[] NOT NULL,
                configured_by uuid NOT NULL,
                next_run_at timestamptz NOT NULL,
                status_code text NOT NULL,
                latest_query_id uuid REFERENCES egais_register_query(id),
                UNIQUE(connection, participant)
            );
            ALTER TABLE egais_register_query ADD COLUMN IF NOT EXISTS schedule_id uuid REFERENCES egais_register_schedule(id);
            ALTER TABLE egais_register_query ADD COLUMN IF NOT EXISTS next_poll_at timestamptz NOT NULL DEFAULT now();
            ALTER TABLE egais_register_query ADD COLUMN IF NOT EXISTS poll_offset integer NOT NULL DEFAULT 0;
            CREATE INDEX IF NOT EXISTS egais_schedule_due ON egais_register_schedule(next_run_at) WHERE enabled;
            CREATE INDEX IF NOT EXISTS egais_register_poll_due ON egais_register_query(next_poll_at) WHERE schedule_id IS NOT NULL;
            """);
        await schema.ExecuteNonQueryAsync();
    }

    public async Task<EgaisRegisterSchedule> SetScheduleAsync(UtmConnection source, Guid actor, bool enabled, int intervalMinutes,
        Guid[] warehouses, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockRegisterAsync(connection, transaction, source, token);
        await inventoryReceipts.CheckWarehousesAsync(transaction, warehouses, token);
        await using var save = Command(connection, transaction, """
            INSERT INTO egais_register_schedule(id, connection, participant, enabled, interval_minutes, warehouse_ids, configured_by,
                next_run_at, status_code)
            VALUES ($1, $2, $3, $4, $5, $6, $7, clock_timestamp(), CASE WHEN $4 THEN 'scheduled' ELSE 'disabled' END)
            ON CONFLICT(connection, participant) DO UPDATE SET
                enabled = excluded.enabled, interval_minutes = excluded.interval_minutes, warehouse_ids = excluded.warehouse_ids,
                configured_by = excluded.configured_by, next_run_at = excluded.next_run_at, status_code = excluded.status_code
            WHERE (egais_register_schedule.enabled, egais_register_schedule.interval_minutes, egais_register_schedule.warehouse_ids)
                IS DISTINCT FROM (excluded.enabled, excluded.interval_minutes, excluded.warehouse_ids)
            RETURNING id;
            """, Guid.CreateVersion7(), source.Name, source.ParticipantId, enabled, intervalMinutes, warehouses, actor);
        if (await save.ExecuteScalarAsync(token) is Guid id)
        {
            await audit.AppendAsync(transaction, actor, "egais.register_schedule_changed", id, token);
        }
        var result = await DescribeScheduleAsync(connection, transaction, source, token);
        await transaction.CommitAsync(token);
        return result;
    }

    public async Task<EgaisRegisterSchedule> GetScheduleAsync(UtmConnection source, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await DescribeScheduleAsync(connection, null, source, token);
    }

    private static async Task<EgaisRegisterSchedule> DescribeScheduleAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        UtmConnection source, CancellationToken token)
    {
        var schedule = await ReadScheduleAsync(connection, transaction, source, token)
            ?? throw Failure(StatusCode.NotFound, "A register schedule has not been configured.");
        var result = new EgaisRegisterSchedule
        {
            Id = schedule.Id.ToString(), Connection = source.Name, Enabled = schedule.Enabled, IntervalMinutes = schedule.Minutes,
            ConfiguredBy = schedule.Actor.ToString(), StatusCode = schedule.Code,
            NextRunAtUtc = schedule.Enabled ? schedule.NextAt.ToString("O", CultureInfo.InvariantCulture) : ""
        };
        result.WarehouseIds.AddRange(schedule.Warehouses.Select(id => id.ToString()));
        if (schedule.Latest is { } latest)
        {
            result.LatestRun = await ReadRegisterAsync(connection, transaction, source, latest, schedule.Actor,
                mayReadOther: true, offset: 0, pageSize: 0, token);
        }
        return result;
    }

    private static async Task<StoredSchedule?> ReadScheduleAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, UtmConnection source,
        CancellationToken token)
    {
        await using var query = Command(connection, transaction, """
            SELECT id, enabled, interval_minutes, warehouse_ids, configured_by, next_run_at, status_code, latest_query_id, clock_timestamp()
            FROM egais_register_schedule WHERE connection = $1 AND participant = $2;
            """, source.Name, source.ParticipantId);
        await using var row = await query.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? new StoredSchedule(row.GetGuid(0), row.GetBoolean(1), row.GetInt32(2), row.GetFieldValue<Guid[]>(3),
            row.GetGuid(4), row.GetDateTime(5), row.GetString(6), row.IsDBNull(7) ? null : row.GetGuid(7), row.GetDateTime(8)) : null;
    }

    public async Task<IReadOnlyList<string>> ListDueSchedulesAsync(string[] sourceKeys, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var query = Command(connection, null, """
            SELECT connection FROM egais_register_schedule
            WHERE enabled AND next_run_at <= clock_timestamp() AND (connection || ':' || participant) = ANY($1)
            ORDER BY next_run_at LIMIT 32;
            """, (object)sourceKeys);
        var due = new List<string>();
        await using var reader = await query.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            due.Add(reader.GetString(0));
        }
        return due;
    }

    public async Task StartDueScheduleAsync(UtmConnection source, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockRegisterAsync(connection, transaction, source, token);
        var schedule = await ReadScheduleAsync(connection, transaction, source, token);
        if (schedule is not { Enabled: true } || schedule.NextAt > schedule.Now)
        {
            return;
        }

        var next = schedule.Now.AddMinutes(schedule.Minutes);
        var status = "query-queued";
        Guid? latest = null;
        if (await RegisterCooldownAsync(connection, transaction, source, token) is { } availableAt)
        {
            next = availableAt;
            status = "waiting-utm-interval";
        }
        else
        {
            var id = Guid.CreateVersion7();
            var businessDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(schedule.Now, source.RegisterTimeZone));
            try
            {
                await EnqueueRegisterAsync(connection, transaction, source, id, schedule.Actor, businessDate, schedule.Warehouses, token);
                await InsertRegisterAsync(connection, transaction, source, id, schedule.Warehouses, schedule.Id, token);
                latest = id;
            }
            catch (RpcException problem) when (problem.StatusCode == StatusCode.FailedPrecondition)
            {
                next = schedule.Now.AddMinutes(1);
                status = "register-rule-unavailable";
            }
        }
        await using var update = Command(connection, transaction, """
            UPDATE egais_register_schedule
            SET next_run_at = $2, status_code = $3, latest_query_id = COALESCE(NULLIF($4, '')::uuid, latest_query_id)
            WHERE id = $1;
            """, schedule.Id, next, status, latest?.ToString() ?? "");
        await update.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
    }

    public async Task<RegisterPoll?> ClaimRegisterPollAsync(string[] sourceKeys, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var query = Command(connection, null, """
            WITH candidate AS (
                SELECT q.id FROM egais_register_query q JOIN integration_exchange e ON e.id = q.id
                WHERE q.schedule_id IS NOT NULL AND e.status IN (3, 5)
                    AND (q.connection || ':' || q.participant) = ANY($1)
                    AND q.dispatched_at > clock_timestamp() - interval '1 hour' AND q.next_poll_at <= clock_timestamp()
                    AND (q.poll_offset > 0 OR NOT EXISTS (SELECT 1 FROM egais_register_evidence a WHERE a.query_id = q.id))
                ORDER BY q.next_poll_at, q.id LIMIT 1 FOR UPDATE OF q SKIP LOCKED
            )
            UPDATE egais_register_query q SET next_poll_at = clock_timestamp() + interval '30 seconds'
            FROM candidate WHERE q.id = candidate.id
            RETURNING q.id, q.connection, q.transport_id, q.poll_offset, q.next_poll_at;
            """, (object)sourceKeys);
        await using var row = await query.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? new RegisterPoll(row.GetGuid(0), row.GetString(1),
            row.IsDBNull(2) ? null : row.GetGuid(2), row.GetInt32(3), row.GetDateTime(4)) : null;
    }

    public async Task FinishRegisterPollAsync(RegisterPoll poll, EgaisRefreshResult page, CancellationToken token)
    {
        var more = page.HasMore && page.NextOffset <= 1_000_000;
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var update = Command(connection, null, """
            UPDATE egais_register_query
            SET next_poll_at = clock_timestamp() + make_interval(secs => $3), poll_offset = $4
            WHERE id = $1 AND next_poll_at = $2;
            """, poll.QueryId, poll.ClaimUntil, more ? 0 : 10, more ? page.NextOffset : 0);
        await update.ExecuteNonQueryAsync(token);
    }

    private sealed record StoredSchedule(Guid Id, bool Enabled, int Minutes, Guid[] Warehouses, Guid Actor, DateTime NextAt,
        string Code, Guid? Latest, DateTime Now);
}

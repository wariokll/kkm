using System.Globalization;
using Npgsql;
using Retail.Egais.V1;
using Retail.Inventory;

namespace Retail.Server.Integrations.Egais;

internal enum UtmImportResult
{
    Added,
    Unchanged,
    Invalid,
    Conflict
}

internal sealed partial class EgaisInboxStore(NpgsqlDataSource dataSource, IntegrationStore exchange, IInventoryEgaisReceipts inventoryReceipts,
    IInventoryEgaisWriteOffs inventoryWriteOffs, Retail.Audit.PostgresAuditJournal audit)
{
    private const string WaybillFields = """
        SELECT d.id, d.position, d.transport_id, d.received_at, d.projection, d.problem, d.has_conflict,
            COALESCE(registration.matches, 0), registration.projection, registration.has_conflict,
            EXISTS(SELECT 1 FROM egais_utm_document peer WHERE peer.connection = d.connection
                AND peer.participant = d.participant AND peer.kind = 1 AND peer.match_key = d.match_key AND peer.id <> d.id)
        """;
    private const string WaybillSource = """
        FROM egais_utm_document d
        LEFT JOIN LATERAL (
            SELECT count(*) OVER() AS matches, r.projection, r.has_conflict
            FROM egais_utm_document r
            WHERE d.match_key <> '' AND r.connection = d.connection AND r.participant = d.participant
                AND r.kind = 2 AND r.match_key = d.match_key
            ORDER BY r.position LIMIT 1
        ) registration ON true
        LEFT JOIN egais_waybill_act a ON a.waybill_id = d.id
        LEFT JOIN integration_exchange e ON e.id = a.id
        """ + " " + SupplierJoin + " " + """
        WHERE d.connection = $1 AND d.participant = $2 AND d.kind = 1
        """;

    public async Task InitializeAsync()
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = Command(connection, transaction, """
            SELECT pg_advisory_xact_lock(18750, 6);
            CREATE TABLE IF NOT EXISTS egais_utm_document (
                id uuid PRIMARY KEY,
                position bigint GENERATED ALWAYS AS IDENTITY UNIQUE,
                connection text NOT NULL,
                participant text NOT NULL,
                kind integer NOT NULL CHECK (kind IN (1, 2)),
                transport_id text NOT NULL,
                source_payload bytea NOT NULL,
                digest bytea NOT NULL,
                match_key text NOT NULL,
                projection bytea NOT NULL,
                problem text NOT NULL,
                has_conflict boolean NOT NULL DEFAULT false,
                refresh_id uuid NOT NULL REFERENCES integration_exchange(id),
                received_at timestamptz NOT NULL DEFAULT now(),
                UNIQUE(connection, participant, kind, transport_id)
            );
            CREATE INDEX IF NOT EXISTS egais_utm_document_match ON egais_utm_document(connection, participant, kind, match_key);
            CREATE INDEX IF NOT EXISTS egais_utm_document_inbox ON egais_utm_document(connection, participant, kind, position);
            CREATE TABLE IF NOT EXISTS egais_utm_document_conflict (
                document_id uuid NOT NULL REFERENCES egais_utm_document(id),
                digest bytea NOT NULL,
                source_payload bytea NOT NULL,
                refresh_id uuid NOT NULL REFERENCES integration_exchange(id),
                observed_at timestamptz NOT NULL DEFAULT now(),
                PRIMARY KEY(document_id, digest)
            );
            """);
        await command.ExecuteNonQueryAsync();
        await InitializeActsAsync(connection, transaction);
        await InitializeWriteOffsAsync(connection, transaction);
        await IndexHistoricalMarksAsync(connection, transaction);
        await InitializeRegistersAsync(connection, transaction);
        await InitializeRegisterSchedulesAsync(connection, transaction);
        await transaction.CommitAsync();
    }

    public async Task<UtmImportResult> SaveAsync(UtmConnection source, Guid refreshId, UtmDocument document, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockSourceAsync(connection, transaction, source, token);
        await using var insert = Command(connection, transaction, """
            INSERT INTO egais_utm_document (id, connection, participant, kind, transport_id, source_payload, digest,
                match_key, projection, problem, refresh_id)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11) ON CONFLICT DO NOTHING;
            """, Guid.CreateVersion7(), source.Name, source.ParticipantId, (int)document.Kind, document.TransportId,
            document.Payload, document.Digest, document.MatchKey, document.Projection, document.ErrorCode, refreshId);
        if (await insert.ExecuteNonQueryAsync(token) == 1)
        {
            await transaction.CommitAsync(token);
            return document.ErrorCode.Length == 0 ? UtmImportResult.Added : UtmImportResult.Invalid;
        }

        await using var lookup = Command(connection, transaction, """
            SELECT id, digest, refresh_id FROM egais_utm_document
            WHERE connection = $1 AND participant = $2 AND kind = $3 AND transport_id = $4 FOR UPDATE;
            """, source.Name, source.ParticipantId, (int)document.Kind, document.TransportId);
        Guid id;
        await using (var row = await lookup.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token))
            {
                throw new InvalidDataException("A duplicate UTM document is missing.");
            }
            if (document.Digest.AsSpan().SequenceEqual(row.GetFieldValue<byte[]>(1)))
            {
                return row.GetGuid(2) != refreshId ? UtmImportResult.Unchanged
                    : document.ErrorCode.Length == 0 ? UtmImportResult.Added : UtmImportResult.Invalid;
            }
            id = row.GetGuid(0);
        }

        await using var flag = Command(connection, transaction, """
            WITH recorded AS (
                INSERT INTO egais_utm_document_conflict(document_id, digest, source_payload, refresh_id)
                VALUES ($1, $2, $3, $4) ON CONFLICT DO NOTHING
            )
            UPDATE egais_utm_document SET has_conflict = true WHERE id = $1 AND NOT has_conflict;
            """, id, document.Digest, document.Payload, refreshId);
        await flag.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
        return UtmImportResult.Conflict;
    }

    public async Task<ListEgaisWaybillsReply> ListAsync(UtmConnection source, long after, int take, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var command = Command(connection, null, WaybillFields + ", " + ActProjection + " " + WaybillSource
            + " AND d.position > $3 ORDER BY d.position LIMIT $4;",
            source.Name, source.ParticipantId, after, take + 1);
        await using var reader = await command.ExecuteReaderAsync(token);
        var reply = new ListEgaisWaybillsReply { NextPosition = after };
        while (await reader.ReadAsync(token))
        {
            if (reply.Waybills.Count == take)
            {
                reply.HasMore = true;
                break;
            }
            var waybill = ReadWaybillWithAct(reader);
            reply.Waybills.Add(waybill.Summary);
            reply.NextPosition = waybill.Summary.Position;
        }
        return reply;
    }

    public async Task<EgaisWaybill?> GetAsync(UtmConnection source, Guid id, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var lookup = FindWaybill(connection, null, source, id);
        await using var reader = await lookup.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? ReadWaybillWithAct(reader) : null;
    }

    private static NpgsqlCommand FindWaybill(NpgsqlConnection connection, NpgsqlTransaction? transaction, UtmConnection source, Guid id) =>
        Command(connection, transaction, WaybillFields + ", " + ActProjection + ", d.source_payload " + WaybillSource
            + " AND d.id = $3;", source.Name, source.ParticipantId, id);

    private static EgaisWaybill ReadWaybillWithAct(NpgsqlDataReader reader)
    {
        var waybill = ReadWaybill(reader);
        if (!reader.IsDBNull(11))
        {
            waybill.Summary.Act = ReadAct(reader, 11);
            if (waybill.Summary.Status == EgaisWaybillStatus.PendingAcceptance)
            {
                waybill.Summary.Status = EgaisWaybillStatus.DecisionRecorded;
            }
        }
        return waybill;
    }

    private static EgaisWaybill ReadWaybill(NpgsqlDataReader row)
    {
        var problem = row.GetString(5);
        var waybill = problem.Length == 0 ? EgaisWaybill.Parser.ParseFrom(row.GetFieldValue<byte[]>(4))
            : new EgaisWaybill { Summary = new EgaisWaybillSummary() };
        var summary = waybill.Summary;
        summary.Id = row.GetGuid(0).ToString();
        summary.Position = row.GetInt64(1);
        summary.TransportId = row.GetString(2);
        summary.ReceivedAtUtc = row.GetDateTime(3).ToString("O", CultureInfo.InvariantCulture);

        var matches = row.GetInt64(7);
        if (row.GetBoolean(6))
        {
            return MarkReview(waybill, "transport-content-conflict");
        }
        if (problem.Length != 0)
        {
            return MarkReview(waybill, problem);
        }
        if (matches > 1 || row.GetBoolean(10))
        {
            return MarkReview(waybill, "registration-match-ambiguous");
        }
        if (matches == 0)
        {
            summary.Status = EgaisWaybillStatus.AwaitingRegistration;
            return waybill;
        }
        if (row.GetBoolean(9))
        {
            return MarkReview(waybill, "registration-content-conflict");
        }
        var registration = EgaisRegistration.Parser.ParseFrom(row.GetFieldValue<byte[]>(8));
        if (registration.Form2ByLine.Count != waybill.Lines.Count
            || waybill.Lines.Any(line => !registration.Form2ByLine.ContainsKey(line.Identity)))
        {
            return MarkReview(waybill, "registration-lines-mismatch");
        }
        foreach (var line in waybill.Lines)
        {
            line.RegisteredForm2 = registration.Form2ByLine[line.Identity];
        }
        summary.RegistrationId = registration.Id;
        summary.Status = EgaisWaybillStatus.PendingAcceptance;
        return waybill;
    }

    private static EgaisWaybill MarkReview(EgaisWaybill waybill, string code)
    {
        waybill.Summary.Status = EgaisWaybillStatus.NeedsReview;
        waybill.Summary.ReviewCode = code;
        return waybill;
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql,
        params object[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }
        return command;
    }

    private static async Task LockSourceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UtmConnection source,
        CancellationToken token)
    {
        // Keep inbox positions in commit order and serialize decisions for this source.
        await using var gate = Command(connection, transaction, "SELECT pg_advisory_xact_lock(18751, hashtext($1));",
            source.Name + ":" + source.ParticipantId);
        await gate.ExecuteNonQueryAsync(token);
    }
}

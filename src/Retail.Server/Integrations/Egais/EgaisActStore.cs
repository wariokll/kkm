using System.Globalization;
using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using Npgsql;
using Retail.Egais.V1;
using Retail.Integrations.V1;
using static Retail.Server.Integrations.IntegrationStore;

namespace Retail.Server.Integrations.Egais;

internal sealed record ActDispatch(EgaisAct Act, byte[] Xml, bool Send);

internal sealed partial class EgaisInboxStore
{
    private const string ActFields = "a.id, a.waybill_id, a.decision_by, a.registration_id, a.act_date, a.decision, ";
    private const string ActBaseProjection = ActFields + """
        CASE WHEN a.status = 1 AND e.status IN (4, 5) THEN 6 ELSE a.status END,
        CASE WHEN a.status = 1 AND e.status IN (4, 5) THEN e.code ELSE a.code END, a.transport_id, a.stock_receipt_id
        """;
    private const string ActProjection = ActFields + """
        CASE WHEN a.status = 1 AND e.status IN (4, 5) THEN 6
             WHEN a.status = 4 AND vendor.accepted AND vendor.rejected THEN 6
             WHEN a.status = 4 AND vendor.accepted THEN 3
             WHEN a.status = 4 AND vendor.rejected THEN 7 ELSE a.status END,
        CASE WHEN a.status = 1 AND e.status IN (4, 5) THEN e.code
             WHEN a.status = 4 AND vendor.accepted AND vendor.rejected THEN 'supplier-reply-conflict'
             WHEN a.status = 4 AND vendor.accepted THEN 'supplier-confirmed'
             WHEN a.status = 4 AND vendor.rejected THEN 'supplier-refused' ELSE a.code END,
        a.transport_id, a.stock_receipt_id
        """;
    private const string SupplierJoin = """
        LEFT JOIN LATERAL (
            SELECT bool_or(accepted) AS accepted, bool_or(NOT accepted) AS rejected
            FROM egais_supplier_reply WHERE act_id = a.id
        ) vendor ON true
        """;

    private static async Task InitializeActsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var schema = Command(connection, transaction, """
            CREATE TABLE IF NOT EXISTS egais_waybill_act (
                id uuid PRIMARY KEY REFERENCES integration_exchange(id),
                waybill_id uuid NOT NULL UNIQUE REFERENCES egais_utm_document(id),
                connection text NOT NULL,
                participant text NOT NULL,
                registration_id text NOT NULL,
                decision_by uuid NOT NULL,
                act_date date NOT NULL,
                decision integer NOT NULL CHECK(decision BETWEEN 1 AND 3),
                request bytea NOT NULL,
                xml bytea NOT NULL,
                status integer NOT NULL DEFAULT 1 CHECK(status BETWEEN 1 AND 6),
                code text NOT NULL DEFAULT 'queued',
                dispatch_started boolean NOT NULL DEFAULT false,
                transport_id uuid,
                UNIQUE(connection, participant, registration_id),
                UNIQUE(connection, participant, transport_id)
            );
            CREATE TABLE IF NOT EXISTS egais_waybill_act_ticket (
                act_id uuid NOT NULL REFERENCES egais_waybill_act(id),
                digest bytea NOT NULL,
                source_payload bytea NOT NULL,
                received_at timestamptz NOT NULL DEFAULT now(),
                PRIMARY KEY(act_id, digest)
            );
            CREATE TABLE IF NOT EXISTS egais_supplier_reply (
                act_id uuid NOT NULL REFERENCES egais_waybill_act(id),
                digest bytea NOT NULL,
                accepted boolean NOT NULL,
                source_payload bytea NOT NULL,
                received_at timestamptz NOT NULL DEFAULT now(),
                PRIMARY KEY(act_id, digest)
            );
            ALTER TABLE egais_waybill_act
                ADD COLUMN IF NOT EXISTS stock_receipt_id uuid UNIQUE REFERENCES inventory_document(id),
                ADD COLUMN IF NOT EXISTS stock_request bytea,
                ADD COLUMN IF NOT EXISTS stock_marks_indexed boolean NOT NULL DEFAULT false;
            CREATE UNIQUE INDEX IF NOT EXISTS egais_posted_registration
                ON egais_waybill_act(participant, registration_id) WHERE stock_receipt_id IS NOT NULL;
            CREATE INDEX IF NOT EXISTS egais_unindexed_receipt_marks
                ON egais_waybill_act(id) WHERE stock_receipt_id IS NOT NULL AND NOT stock_marks_indexed;
            """);
        await schema.ExecuteNonQueryAsync();
    }

    public async Task<SubmitEgaisActReply> SubmitActAsync(UtmConnection source, Guid id, Guid waybillId, Guid actor, DateOnly date,
        SubmitEgaisActRequest request, CancellationToken token)
    {
        var storedRequest = request.ToByteArray();
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockSourceAsync(connection, transaction, source, token);
        await using (var lookup = FindAct(connection, transaction, source, id))
        await using (var row = await lookup.ExecuteReaderAsync(token))
        {
            if (await row.ReadAsync(token))
            {
                var existing = ReadAct(row, 0);
                if (existing.DecisionBy != actor.ToString())
                {
                    throw Failure(StatusCode.PermissionDenied, "The act belongs to another employee.");
                }
                if (!row.GetFieldValue<byte[]>(10).AsSpan().SequenceEqual(storedRequest))
                {
                    throw Failure(StatusCode.AlreadyExists, "The act ID has different parameters.");
                }
                return new SubmitEgaisActReply { Act = existing, Duplicate = true };
            }
        }

        EgaisWaybill bill;
        byte[] xml;
        await using (var lookup = FindWaybill(connection, transaction, source, waybillId))
        await using (var row = await lookup.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token))
            {
                throw Failure(StatusCode.NotFound, "The incoming waybill does not exist.");
            }
            bill = ReadWaybillWithAct(row);
            if (bill.Summary.Act is not null)
            {
                throw Failure(StatusCode.AlreadyExists, "A decision for this waybill is already recorded.");
            }
            if (bill.Summary.Status != EgaisWaybillStatus.PendingAcceptance)
            {
                throw Failure(StatusCode.FailedPrecondition, "The incoming waybill is not ready for a decision.");
            }
            xml = UtmWaybillAct.BuildXml(request, bill, row.GetFieldValue<byte[]>(21));
        }

        await using var recorded = Command(connection, transaction, """
            SELECT EXISTS(SELECT 1 FROM egais_waybill_act WHERE connection = $1 AND participant = $2 AND registration_id = $3);
            """, source.Name, source.ParticipantId, bill.Summary.RegistrationId);
        if (await recorded.ExecuteScalarAsync(token) is true)
        {
            throw Failure(StatusCode.AlreadyExists, "A decision for this registration is already recorded.");
        }
        var queued = await exchange.EnqueueAsync(connection, transaction, id, actor, date, new EnqueueIntegrationRequest
        {
            Adapter = UtmInboxAdapter.AdapterName, Operation = UtmInboxAdapter.SendActOperation,
            BusinessDate = request.BusinessDate, Payload = ByteString.CopyFrom(storedRequest)
        }, operationAvailable: true, token);
        if (queued.Duplicate)
        {
            throw Failure(StatusCode.AlreadyExists, "The ID is already in use by another exchange operation.");
        }
        await using var insert = Command(connection, transaction, """
            INSERT INTO egais_waybill_act(id, waybill_id, connection, participant, registration_id,
                decision_by, act_date, decision, request, xml)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10);
            """, id, waybillId, source.Name, source.ParticipantId, bill.Summary.RegistrationId, actor, date,
            (int)request.Decision, storedRequest, xml);
        await insert.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
        return new SubmitEgaisActReply
        {
            Act = new EgaisAct
            {
                Id = request.Id, WaybillId = request.WaybillId, RegistrationId = bill.Summary.RegistrationId,
                DecisionBy = actor.ToString(), Date = request.BusinessDate, Decision = request.Decision, Status = EgaisActStatus.Queued,
                StatusCode = "queued"
            }
        };
    }

    public async Task<EgaisAct?> GetActAsync(UtmConnection source, Guid id, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var lookup = FindAct(connection, null, source, id);
        await using var row = await lookup.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? ReadAct(row, 0) : null;
    }

    public async Task<ActDispatch?> PrepareActAsync(UtmConnection source, Guid id, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockSourceAsync(connection, transaction, source, token);
        EgaisAct act;
        byte[] xml;
        await using (var lookup = FindAct(connection, transaction, source, id))
        await using (var row = await lookup.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token))
            {
                return null;
            }
            act = ReadAct(row, 0);
            xml = row.GetFieldValue<byte[]>(11);
            if (act.Status != EgaisActStatus.Queued || row.GetBoolean(12))
            {
                return new ActDispatch(act, xml, Send: false);
            }
        }

        bool ready;
        await using (var lookup = FindWaybill(connection, transaction, source, Guid.Parse(act.WaybillId)))
        await using (var row = await lookup.ExecuteReaderAsync(token))
        {
            ready = await row.ReadAsync(token) && ReadWaybill(row).Summary is { Status: EgaisWaybillStatus.PendingAcceptance } summary
                && summary.RegistrationId == act.RegistrationId;
        }
        if (!ready)
        {
            await SetActStatusAsync(connection, transaction, id, EgaisActStatus.NeedsReview, "waybill-changed", token);
            act.Status = EgaisActStatus.NeedsReview;
            act.StatusCode = "waybill-changed";
        }
        else
        {
            await using var begin = Command(connection, transaction, """
                UPDATE egais_waybill_act SET dispatch_started = true WHERE id = $1;
                """, id);
            await begin.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
        return new ActDispatch(act, xml, ready);
    }

    public async Task<string> UpdateActDispatchAsync(UtmConnection source, Guid id, Guid? transport, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockSourceAsync(connection, transaction, source, token);
        var code = "utm-outcome-unknown";
        if (transport is { } transportId)
        {
            await using var sent = Command(connection, transaction, """
                UPDATE egais_waybill_act SET transport_id = COALESCE(transport_id, $2), status = CASE WHEN status = 1 THEN 2 ELSE status END,
                    code = CASE WHEN status = 1 THEN 'utm-submitted' ELSE code END
                WHERE id = $1 AND (transport_id IS NULL OR transport_id = $2)
                    AND NOT EXISTS (SELECT 1 FROM egais_waybill_act peer WHERE peer.id <> $1 AND peer.connection = $3
                        AND peer.participant = $4 AND peer.transport_id = $2);
                """, id, transportId, source.Name, source.ParticipantId);
            code = "utm-submitted";
            if (await sent.ExecuteNonQueryAsync(token) == 0)
            {
                code = "transport-id-conflict";
                await SetActStatusAsync(connection, transaction, id, EgaisActStatus.NeedsReview, code, token);
            }
        }
        else
        {
            await using var uncertain = Command(connection, transaction, """
                UPDATE egais_waybill_act SET status = $2, code = $3 WHERE id = $1 AND status = 1;
                """, id, (int)EgaisActStatus.NeedsReview, code);
            await uncertain.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
        return code;
    }

    public async Task<bool> ApplyActTicketAsync(UtmConnection source, UtmActTicket ticket, byte[] bytes, CancellationToken token)
    {
        var reply = ticket.ReplyId ?? ticket.TransportId;
        if (reply is null)
        {
            return false;
        }

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockSourceAsync(connection, transaction, source, token);
        await using var candidate = Command(connection, transaction, $"""
            SELECT {ActBaseProjection} FROM egais_waybill_act a JOIN integration_exchange e ON e.id = a.id
            WHERE a.connection = $1 AND a.participant = $2 AND a.dispatch_started
                AND (a.id = $3 OR a.transport_id = $4 OR a.transport_id = $5) LIMIT 2;
            """, source.Name, source.ParticipantId, ticket.OperationId ?? Guid.Empty,
            ticket.ReplyId ?? Guid.Empty, ticket.TransportId ?? Guid.Empty);
        EgaisAct act;
        await using (var row = await candidate.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token))
            {
                return false;
            }
            act = ReadAct(row, 0);
            if (await row.ReadAsync(token) || ticket.OperationId is { } identity && act.Id != identity.ToString()
                || ticket.RegistrationId.Length != 0 && act.RegistrationId != ticket.RegistrationId)
            {
                return false;
            }
        }

        var known = UtmWaybillAct.ParseGuid(act.TransportId);
        if (known is { } transport && transport != ticket.ReplyId && transport != ticket.TransportId
            || known is null && (ticket.OperationId is null || act.RegistrationId != ticket.RegistrationId)
            || ticket.Final && ticket.RegistrationId.Length == 0)
        {
            return false;
        }

        var id = Guid.Parse(act.Id);
        await using var insert = Command(connection, transaction, """
            INSERT INTO egais_waybill_act_ticket(act_id, digest, source_payload) VALUES ($1, $2, $3) ON CONFLICT DO NOTHING;
            """, id, SHA256.HashData(bytes), bytes);
        if (await insert.ExecuteNonQueryAsync(token) == 0)
        {
            return false;
        }

        var status = TicketStatus(act, ticket);
        var code = status switch
        {
            EgaisActStatus.AwaitingTicket => "document-accepted",
            EgaisActStatus.Confirmed => "act-confirmed",
            EgaisActStatus.AwaitingSupplier => "awaiting-supplier",
            EgaisActStatus.Rejected => "act-rejected",
            _ => "ticket-conflict"
        };
        await using var save = Command(connection, transaction, """
            UPDATE egais_waybill_act SET status = $2, code = $3, transport_id = COALESCE(transport_id, $4) WHERE id = $1;
            """, id, (int)status, code, known ?? reply.Value);
        await save.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
        return true;
    }

    private static EgaisActStatus TicketStatus(EgaisAct act, UtmActTicket ticket)
    {
        var next = !ticket.Accepted ? EgaisActStatus.Rejected
            : !ticket.Final ? EgaisActStatus.AwaitingTicket
            : act.Decision == EgaisActDecision.Differences ? EgaisActStatus.AwaitingSupplier : EgaisActStatus.Confirmed;
        if (act.Status is EgaisActStatus.Confirmed or EgaisActStatus.Rejected or EgaisActStatus.AwaitingSupplier)
        {
            return next == act.Status || next == EgaisActStatus.AwaitingTicket ? act.Status : EgaisActStatus.NeedsReview;
        }
        return act.StatusCode is "ticket-conflict" or "transport-id-conflict" ? EgaisActStatus.NeedsReview : next;
    }

    private static Task<int> SetActStatusAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id,
        EgaisActStatus status, string code, CancellationToken token) =>
        ExecuteAsync(Command(connection, transaction, "UPDATE egais_waybill_act SET status = $2, code = $3 WHERE id = $1;",
            id, (int)status, code), token);

    private static async Task<int> ExecuteAsync(NpgsqlCommand command, CancellationToken token)
    {
        await using (command)
        {
            return await command.ExecuteNonQueryAsync(token);
        }
    }

    private static NpgsqlCommand FindAct(NpgsqlConnection connection, NpgsqlTransaction? transaction, UtmConnection source, Guid id) =>
        Command(connection, transaction, $"""
            SELECT {ActProjection}, a.request, a.xml, a.dispatch_started, a.stock_request
            FROM egais_waybill_act a JOIN integration_exchange e ON e.id = a.id
            {SupplierJoin}
            WHERE a.connection = $1 AND a.participant = $2 AND a.id = $3;
            """, source.Name, source.ParticipantId, id);

    private static EgaisAct ReadAct(NpgsqlDataReader row, int field) => new()
    {
        Id = row.GetGuid(field).ToString(), WaybillId = row.GetGuid(field + 1).ToString(),
        DecisionBy = row.GetGuid(field + 2).ToString(), RegistrationId = row.GetString(field + 3),
        Date = row.GetFieldValue<DateOnly>(field + 4).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        Decision = (EgaisActDecision)row.GetInt32(field + 5), Status = (EgaisActStatus)row.GetInt32(field + 6),
        StatusCode = row.GetString(field + 7), TransportId = row.IsDBNull(field + 8) ? "" : row.GetGuid(field + 8).ToString(),
        StockReceiptId = row.IsDBNull(field + 9) ? "" : row.GetGuid(field + 9).ToString()
    };

    public async Task<bool> ApplySupplierReplyAsync(UtmConnection source, UtmSupplierReply reply, byte[] bytes, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockSourceAsync(connection, transaction, source, token);
        await using var query = Command(connection, transaction, """
            SELECT a.id, d.projection FROM egais_waybill_act a JOIN egais_utm_document d ON d.id = a.waybill_id
            WHERE a.connection = $1 AND a.participant = $2 AND a.registration_id = $3 AND a.decision = $4
                AND a.dispatch_started;
            """, source.Name, source.ParticipantId, reply.RegistrationId, (int)EgaisActDecision.Differences);
        Guid actId;
        await using (var row = await query.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token)
                || EgaisWaybill.Parser.ParseFrom(row.GetFieldValue<byte[]>(1)).Summary.SenderId != reply.SupplierId)
            {
                return false;
            }
            actId = row.GetGuid(0);
        }
        await using var insert = Command(connection, transaction, """
            INSERT INTO egais_supplier_reply(act_id, digest, accepted, source_payload) VALUES ($1, $2, $3, $4) ON CONFLICT DO NOTHING;
            """, actId, SHA256.HashData(bytes), reply.Accepted, bytes);
        var added = await insert.ExecuteNonQueryAsync(token) == 1;
        await transaction.CommitAsync(token);
        return added;
    }
}

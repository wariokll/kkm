using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using Npgsql;
using Retail.Egais.V1;
using Retail.Integrations.V1;
using Retail.Inventory;
using static Retail.Server.Integrations.IntegrationStore;

namespace Retail.Server.Integrations.Egais;

internal sealed record WriteOffDispatch(EgaisWriteOff Act, byte[] Xml, bool Send);

internal sealed partial class EgaisInboxStore
{
    private const string WriteOffProjection = """
        SELECT w.id, w.actor_id, w.request, w.xml,
            CASE WHEN w.status = 1 AND e.status IN (4, 5) THEN 5 ELSE w.status END,
            CASE WHEN w.status = 1 AND e.status IN (4, 5) THEN e.code ELSE w.code END,
            w.dispatch_started, w.transport_id, w.registration_id, w.stock_document_id
        FROM egais_write_off w JOIN integration_exchange e ON e.id = w.id
        WHERE w.connection = $1 AND w.participant = $2
        """;

    private static async Task InitializeWriteOffsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var schema = Command(connection, transaction, """
            CREATE TABLE IF NOT EXISTS egais_write_off (
                id uuid PRIMARY KEY REFERENCES integration_exchange(id),
                connection text NOT NULL,
                participant text NOT NULL,
                actor_id uuid NOT NULL,
                request bytea NOT NULL,
                xml bytea NOT NULL,
                status integer NOT NULL DEFAULT 1 CHECK(status BETWEEN 1 AND 5),
                code text NOT NULL DEFAULT 'queued',
                dispatch_started boolean NOT NULL DEFAULT false,
                transport_id uuid,
                registration_id text NOT NULL DEFAULT '',
                stock_document_id uuid UNIQUE REFERENCES inventory_document(id),
                UNIQUE(connection, participant, transport_id)
            );
            CREATE TABLE IF NOT EXISTS egais_write_off_ticket (
                act_id uuid NOT NULL REFERENCES egais_write_off(id),
                digest bytea NOT NULL,
                source_payload bytea NOT NULL,
                received_at timestamptz NOT NULL DEFAULT statement_timestamp(),
                PRIMARY KEY(act_id, digest)
            );
            CREATE UNIQUE INDEX IF NOT EXISTS egais_write_off_reg_id ON egais_write_off(participant, registration_id)
                WHERE registration_id <> '';
            """);
        await schema.ExecuteNonQueryAsync();
    }

    public async Task<SubmitEgaisWriteOffReply> SubmitWriteOffAsync(UtmConnection source, Guid id, Guid warehouse, Guid actor, DateOnly date,
        SubmitEgaisWriteOffRequest request, CancellationToken token)
    {
        var stored = request.ToByteArray();
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockSourceAsync(connection, transaction, source, token);
        if (await FindWriteOffAsync(connection, transaction, source, id, token) is { } existing)
        {
            if (existing.Act.RequestedBy != actor.ToString())
            {
                throw Failure(StatusCode.PermissionDenied, "The act belongs to another employee.");
            }
            if (!existing.Request.AsSpan().SequenceEqual(stored))
            {
                throw Failure(StatusCode.AlreadyExists, "This write-off ID already has different details.");
            }
            return new SubmitEgaisWriteOffReply { Act = existing.Act, Duplicate = true };
        }

        var selections = request.Lines.Select(line => new EgaisWriteOffSelection(line.LotId, line.QuantityMilli, line.Marks.ToArray())).ToArray();
        var allocations = await inventoryWriteOffs.ReserveAsync(transaction, id, warehouse, source.ParticipantId, selections, token);
        var positions = await ReadWriteOffPositionsAsync(connection, transaction, source, allocations, token);
        var xml = UtmWriteOff.BuildXml(request, source.ParticipantId, positions);
        var queued = await exchange.EnqueueAsync(connection, transaction, id, actor, date, new EnqueueIntegrationRequest
        {
            Adapter = UtmInboxAdapter.AdapterName, Operation = UtmInboxAdapter.SendWriteOffOperation,
            BusinessDate = request.BusinessDate, Payload = ByteString.CopyFrom(stored)
        }, operationAvailable: true, token);
        if (queued.Duplicate)
        {
            throw Failure(StatusCode.AlreadyExists, "The ID is already in use by another exchange operation.");
        }
        await using var save = Command(connection, transaction, """
            INSERT INTO egais_write_off(id, connection, participant, actor_id, request, xml) VALUES ($1, $2, $3, $4, $5, $6);
            """, id, source.Name, source.ParticipantId, actor, stored, xml);
        await save.ExecuteNonQueryAsync(token);
        await audit.AppendAsync(transaction, actor, "egais.write_off_queued", id, token);
        await transaction.CommitAsync(token);
        return new SubmitEgaisWriteOffReply
        {
            Act = new EgaisWriteOff { Request = request, RequestedBy = actor.ToString(), Status = EgaisWriteOffStatus.Queued, StatusCode = "queued" }
        };
    }

    private static async Task<IReadOnlyList<UtmWriteOffPosition>> ReadWriteOffPositionsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, UtmConnection source, IReadOnlyList<EgaisWriteOffAllocation> allocations, CancellationToken token)
    {
        var positions = new List<UtmWriteOffPosition>(allocations.Count);
        foreach (var receipt in allocations.GroupBy(line => line.ReceiptId))
        {
            await using var lookup = Command(connection, transaction, """
                SELECT a.stock_request, d.projection FROM egais_waybill_act a JOIN egais_utm_document d ON d.id = a.waybill_id
                WHERE a.stock_receipt_id = $1 AND a.participant = $2;
                """, receipt.Key, source.ParticipantId);
            await using var row = await lookup.ExecuteReaderAsync(token);
            if (!await row.ReadAsync(token))
            {
                throw Failure(StatusCode.FailedPrecondition, "A selected lot belongs to a different participant or lacks original EGAIS units.");
            }
            var mapping = PostEgaisReceiptRequest.Parser.ParseFrom(row.GetFieldValue<byte[]>(0)).Lines.ToDictionary(line => line.Identity, StringComparer.Ordinal);
            var original = EgaisWaybill.Parser.ParseFrom(row.GetFieldValue<byte[]>(1)).Lines.ToDictionary(line => line.Identity, StringComparer.Ordinal);
            foreach (var line in receipt)
            {
                if (!mapping.TryGetValue(line.WaybillLine, out var units) || !original.TryGetValue(line.WaybillLine, out var item))
                {
                    throw Failure(StatusCode.FailedPrecondition, "The original EGAIS line mapping is unavailable.");
                }
                positions.Add(new UtmWriteOffPosition(line.Form2, WriteOffQuantity(line.Selection.QuantityMilli, item.UnitType,
                    units.StockUnitsPerWaybillUnit), line.Selection.Marks));
            }
        }
        return positions;
    }

    private static decimal WriteOffQuantity(long quantityMilli, string unitType, string stockUnits)
    {
        if (unitType == "Packed" && stockUnits == "1" && quantityMilli % 1000 == 0)
        {
            return quantityMilli / 1000;
        }
        if (unitType == "Unpacked")
        {
            var (factor, scale) = DecimalDigits(stockUnits);
            var denominator = decimal.Parse(stockUnits, CultureInfo.InvariantCulture);
            try
            {
                var amount = quantityMilli / 1000m / denominator;
                var (digits, amountScale) = DecimalDigits(amount.ToString("0.############################", CultureInfo.InvariantCulture));
                if (digits * factor * 1000 == (BigInteger)quantityMilli * BigInteger.Pow(10, scale + amountScale))
                {
                    return amount;
                }
            }
            catch (OverflowException)
            {
                throw Failure(StatusCode.InvalidArgument, "The quantity is outside the EGAIS volume range.");
            }
        }
        throw Failure(StatusCode.InvalidArgument, "The quantity must convert exactly to whole bottles or to EGAIS volume.");
    }

    public async Task<EgaisWriteOff?> GetWriteOffAsync(UtmConnection source, Guid id, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return (await FindWriteOffAsync(connection, null, source, id, token))?.Act;
    }

    public async Task<WriteOffDispatch?> PrepareWriteOffAsync(UtmConnection source, Guid id, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockSourceAsync(connection, transaction, source, token);
        var stored = await FindWriteOffAsync(connection, transaction, source, id, token);
        if (stored is null)
        {
            return null;
        }
        var send = stored.Act.Status == EgaisWriteOffStatus.Queued && !stored.Dispatched;
        if (send)
        {
            await using var start = Command(connection, transaction, "UPDATE egais_write_off SET dispatch_started = true WHERE id = $1;", id);
            await start.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
        return new WriteOffDispatch(stored.Act, stored.Xml, send);
    }

    public async Task<string> RecordWriteOffDispatchAsync(UtmConnection source, Guid id, Guid? transport, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockSourceAsync(connection, transaction, source, token);
        var code = transport.HasValue ? "utm-submitted" : "utm-outcome-unknown";
        var state = transport.HasValue ? EgaisWriteOffStatus.AwaitingTicket : EgaisWriteOffStatus.NeedsReview;
        if (transport is { } accepted && !await WriteOffIdentityIsUniqueAsync(connection, transaction, source, id, accepted, "", token))
        {
            transport = null;
            state = EgaisWriteOffStatus.NeedsReview;
            code = "transport-id-conflict";
        }
        await using var update = Command(connection, transaction, """
            UPDATE egais_write_off SET status = $2, code = $3, transport_id = COALESCE(transport_id, $4)
            WHERE id = $1 AND status = 1;
            """, id, (int)state, code, (object?)transport ?? DBNull.Value);
        update.Parameters[3].NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid;
        await update.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
        return code;
    }

    public async Task<bool> ApplyWriteOffTicketAsync(UtmConnection source, UtmActTicket ticket, byte[] payload, CancellationToken token)
    {
        if ((ticket.ReplyId ?? ticket.TransportId) is not { } reply || ticket.RegistrationId.Length > 80
            || ticket.Final && ticket.Accepted && ticket.RegistrationId.Length == 0)
        {
            return false;
        }
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockSourceAsync(connection, transaction, source, token);
        await using var candidates = Command(connection, transaction, WriteOffProjection + " " + """
            AND w.dispatch_started AND (w.id = $3 OR w.transport_id IN ($4, $5)) LIMIT 2;
            """, source.Name, source.ParticipantId, ticket.OperationId ?? Guid.Empty, ticket.ReplyId ?? Guid.Empty,
            ticket.TransportId ?? Guid.Empty);
        StoredWriteOff stored;
        await using (var row = await candidates.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token))
            {
                return false;
            }
            stored = ReadWriteOff(row);
            if (await row.ReadAsync(token))
            {
                return false;
            }
        }

        var act = stored.Act;
        var id = Guid.Parse(act.Request.Id);
        var known = UtmWaybillAct.ParseGuid(act.TransportId);
        if (ticket.OperationId is { } identity && identity != id
            || known is { } transport && transport != ticket.ReplyId && transport != ticket.TransportId
            || known is null && ticket.OperationId != id
            || act.RegistrationId.Length != 0 && ticket.RegistrationId.Length != 0 && act.RegistrationId != ticket.RegistrationId)
        {
            return false;
        }
        var registration = act.RegistrationId.Length != 0 ? act.RegistrationId : ticket.RegistrationId;
        if (!await WriteOffIdentityIsUniqueAsync(connection, transaction, source, id, known ?? reply, registration, token))
        {
            return false;
        }
        await using var evidence = Command(connection, transaction, """
            INSERT INTO egais_write_off_ticket(act_id, digest, source_payload) VALUES ($1, $2, $3) ON CONFLICT DO NOTHING;
            """, id, SHA256.HashData(payload), payload);
        if (await evidence.ExecuteNonQueryAsync(token) == 0)
        {
            return false;
        }

        var next = !ticket.Accepted ? EgaisWriteOffStatus.Rejected
            : ticket.Final ? EgaisWriteOffStatus.Confirmed : EgaisWriteOffStatus.AwaitingTicket;
        var actor = Guid.Parse(act.RequestedBy);
        var stockId = act.StockDocumentId;
        if (ticket.Reversal || act.StatusCode is "ticket-conflict" or "transport-id-conflict"
            || act.Status is EgaisWriteOffStatus.Confirmed or EgaisWriteOffStatus.Rejected && next != act.Status && next != EgaisWriteOffStatus.AwaitingTicket)
        {
            next = EgaisWriteOffStatus.NeedsReview;
        }
        else if (act.Status is EgaisWriteOffStatus.Confirmed or EgaisWriteOffStatus.Rejected)
        {
            next = act.Status;
        }
        else if (next == EgaisWriteOffStatus.Confirmed)
        {
            var posting = await inventoryWriteOffs.PostAsync(transaction, id, actor, stored.Request, token);
            if (posting.Duplicate)
            {
                throw Failure(StatusCode.AlreadyExists, "The write-off ID already belongs to a stock document.");
            }
            stockId = posting.DocumentId;
        }
        else if (next == EgaisWriteOffStatus.Rejected)
        {
            await inventoryWriteOffs.ReleaseAsync(transaction, id, token);
        }

        var code = next switch
        {
            EgaisWriteOffStatus.Confirmed => "act-confirmed",
            EgaisWriteOffStatus.Rejected => "act-rejected",
            EgaisWriteOffStatus.AwaitingTicket => "document-accepted",
            _ => "ticket-conflict"
        };
        await using var save = Command(connection, transaction, """
            UPDATE egais_write_off SET status = $2, code = $3, transport_id = $4, registration_id = $5, stock_document_id = NULLIF($6, '')::uuid
            WHERE id = $1;
            """, id, (int)next, code, known ?? reply, registration, stockId);
        await save.ExecuteNonQueryAsync(token);
        if (next != act.Status)
        {
            await audit.AppendAsync(transaction, actor, "egais.write_off_" + code.Replace('-', '_'), id, token);
        }
        await transaction.CommitAsync(token);
        return true;
    }

    private static async Task<bool> WriteOffIdentityIsUniqueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UtmConnection source,
        Guid id, Guid transport, string registration, CancellationToken token)
    {
        await using var lookup = Command(connection, transaction, """
            SELECT 1 FROM egais_write_off WHERE id <> $1 AND participant = $2
              AND ((connection = $3 AND transport_id = $4) OR ($5 <> '' AND registration_id = $5));
            """, id, source.ParticipantId, source.Name, transport, registration);
        return await lookup.ExecuteScalarAsync(token) is null;
    }

    private static async Task<StoredWriteOff?> FindWriteOffAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        UtmConnection source, Guid id, CancellationToken token)
    {
        await using var query = Command(connection, transaction, WriteOffProjection + " AND w.id = $3;",
            source.Name, source.ParticipantId, id);
        await using var row = await query.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? ReadWriteOff(row) : null;
    }

    private static StoredWriteOff ReadWriteOff(NpgsqlDataReader row)
    {
        var request = row.GetFieldValue<byte[]>(2);
        return new StoredWriteOff(new EgaisWriteOff
        {
            Request = SubmitEgaisWriteOffRequest.Parser.ParseFrom(request), RequestedBy = row.GetGuid(1).ToString(),
            Status = (EgaisWriteOffStatus)row.GetInt32(4), StatusCode = row.GetString(5),
            TransportId = row.IsDBNull(7) ? "" : row.GetGuid(7).ToString(),
            RegistrationId = row.GetString(8), StockDocumentId = row.IsDBNull(9) ? "" : row.GetGuid(9).ToString()
        }, request, row.GetFieldValue<byte[]>(3), row.GetBoolean(6));
    }

    private sealed record StoredWriteOff(EgaisWriteOff Act, byte[] Request, byte[] Xml, bool Dispatched);
}

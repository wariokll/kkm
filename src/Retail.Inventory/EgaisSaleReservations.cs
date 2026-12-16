using Google.Protobuf;
using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeEgaisSaleReservationsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 21;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }
        await using var schema = Command(transaction, """
            CREATE TABLE inventory_egais_sale_reservation (
                reservation_id uuid PRIMARY KEY,
                receipt_id uuid NOT NULL,
                cashier_id uuid NOT NULL,
                register_id uuid NOT NULL,
                warehouse_id uuid NOT NULL REFERENCES inventory_warehouse(id),
                request bytea NOT NULL,
                expires_at timestamptz NOT NULL
            );
            CREATE INDEX inventory_egais_sale_reservation_receipt ON inventory_egais_sale_reservation(receipt_id, expires_at);
            CREATE TABLE inventory_egais_reserved_mark (
                reservation_id uuid NOT NULL REFERENCES inventory_egais_sale_reservation(reservation_id),
                code text NOT NULL REFERENCES inventory_egais_mark(code),
                PRIMARY KEY (reservation_id, code)
            );
            CREATE INDEX inventory_egais_reserved_mark_code ON inventory_egais_reserved_mark(code, reservation_id);
            INSERT INTO inventory_schema VALUES (21);
            """);
        await schema.ExecuteNonQueryAsync();
    }

    public Task<ReserveEgaisSaleReply> ReserveEgaisSaleAsync(Guid actor, Guid receipt, Guid register, Guid warehouse, Guid epoch, Guid reservation,
        SaleLineData[] lines, (string Code, Guid? Product)[] scans, CancellationToken token) =>
        WriteAsync(async transaction =>
        {
            await RequireRegisterEpochAsync(transaction, epoch, token);
            await RequireMarkedSaleNotCancelledAsync(transaction, receipt, token);
            await CheckStockLinesAsync(transaction, warehouse, lines, token);
            var request = new ReserveEgaisSaleRequest { WarehouseId = warehouse.ToString() };
            request.Lines.AddRange(lines.OrderBy(line => line.Product)
                .Select(line => new SaleLine { ProductId = line.Product.ToString(), QuantityMilli = line.Quantity }));
            request.Marks.AddRange(scans.OrderBy(scan => scan.Code, StringComparer.Ordinal)
                .Select(scan => new EgaisMarkScan { Code = scan.Code, ProductId = scan.Product!.Value.ToString() }));
            var payload = request.ToByteArray();
            var existing = await ReadEgaisReservationAsync(transaction, actor, receipt, register, reservation, token);
            if (existing is not null && !existing.Request.AsSpan().SequenceEqual(payload))
            {
                throw Failure(StatusCode.AlreadyExists, "The EGAIS reservation already has different receipt details.");
            }
            if (existing is { Active: false })
            {
                throw Failure(StatusCode.FailedPrecondition, "The EGAIS reservation has expired or was released.");
            }
            if (existing is { SendingStarted: true })
            {
                throw Failure(StatusCode.FailedPrecondition, "The EGAIS cheque has already been submitted for this reservation.");
            }
            if (existing is null)
            {
                await RequireSaleWithoutPiotMarksAsync(transaction, lines, token);
                await using var findActive = Command(transaction, """
                    SELECT EXISTS (SELECT 1 FROM inventory_egais_sale_reservation
                        WHERE receipt_id = $1 AND expires_at > statement_timestamp());
                    """, receipt);
                if (await findActive.ExecuteScalarAsync(token) is true)
                {
                    throw Failure(StatusCode.AlreadyExists, "The receipt already has an active EGAIS reservation.");
                }
            }
            await using var posted = Command(transaction, """
                SELECT EXISTS (SELECT 1 FROM inventory_document WHERE id = $1)
                    OR EXISTS (SELECT 1 FROM prototype_events WHERE event_id = $1)
                    OR EXISTS (SELECT 1 FROM inventory_marked_sale WHERE receipt_id = $1);
                """, receipt);
            if (await posted.ExecuteScalarAsync(token) is true)
            {
                throw Failure(StatusCode.AlreadyExists, "This receipt is already posted or reserved.");
            }
            await RequireEgaisMarkCountAsync(transaction, lines, scans, token);
            var marks = await ReadEgaisMarksAsync(transaction, warehouse, scans, reservation, token);
            var reply = new ReserveEgaisSaleReply { Marks = { marks.Marks } };
            if (marks.Marks.Any(mark => mark.Status != EgaisMarkStatus.Available))
            {
                return reply;
            }
            if (marks.Marks.Select(mark => mark.ParticipantId).Distinct(StringComparer.Ordinal).Skip(1).Any())
            {
                throw Failure(StatusCode.FailedPrecondition, "EGAIS marks from different participants require separate receipts.");
            }

            var expires = existing is { Active: true } ? existing.ExpiresAt
                : await WriteEgaisReservationAsync(transaction, actor, receipt, register, warehouse, reservation, payload, scans, token);
            reply.ExpiresAtUnixSeconds = new DateTimeOffset(expires).ToUnixTimeSeconds();
            return reply;
        }, token);

    public Task<ReleaseEgaisSaleReply> ReleaseEgaisSaleAsync(Guid actor, Guid receipt, Guid register, Guid epoch, Guid reservation,
        CancellationToken token) =>
        WriteAsync(async transaction =>
        {
            await RequireRegisterEpochAsync(transaction, epoch, token);
            var existing = await ReadEgaisReservationAsync(transaction, actor, receipt, register, reservation, token);
            if (existing is { Active: true, SendingStarted: true })
            {
                throw Failure(StatusCode.FailedPrecondition, "The cheque was sent to UTM. Its outcome must be reconciled before releasing marks.");
            }
            if (existing is { Active: true })
            {
                await using var release = Command(transaction, """
                    UPDATE inventory_egais_sale_reservation SET expires_at = statement_timestamp() WHERE reservation_id = $1;
                    """, reservation);
                await release.ExecuteNonQueryAsync(token);
            }
            return new ReleaseEgaisSaleReply();
        }, token);

    private static async Task<EgaisReservation?> ReadEgaisReservationAsync(NpgsqlTransaction transaction, Guid actor, Guid receipt,
        Guid register, Guid reservation, CancellationToken token)
    {
        await using var lookup = Command(transaction, """
            SELECT cashier_id, register_id, receipt_id, request, expires_at, expires_at > statement_timestamp(),
                EXISTS(SELECT 1 FROM inventory_egais_sale_cheque cheque WHERE cheque.reservation_id = $1)
            FROM inventory_egais_sale_reservation WHERE reservation_id = $1;
            """, reservation);
        await using var row = await lookup.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
        {
            return null;
        }
        if (row.GetGuid(0) != actor || row.GetGuid(1) != register || row.GetGuid(2) != receipt)
        {
            throw Failure(StatusCode.PermissionDenied, "This EGAIS reservation belongs to another cashier or register.");
        }
        return new EgaisReservation(row.GetFieldValue<byte[]>(3), row.GetDateTime(4), row.GetBoolean(5), row.GetBoolean(6));
    }

    private static async Task<DateTime> WriteEgaisReservationAsync(NpgsqlTransaction transaction, Guid actor, Guid receipt, Guid register,
        Guid warehouse, Guid reservation, byte[] request, (string Code, Guid? Product)[] scans, CancellationToken token)
    {
        await using var create = Command(transaction, """
            INSERT INTO inventory_egais_sale_reservation(reservation_id, receipt_id, cashier_id, register_id, warehouse_id, request, expires_at)
            VALUES ($1, $2, $3, $4, $5, $6, statement_timestamp() + interval '3 minutes')
            RETURNING expires_at;
            """, reservation, receipt, actor, register, warehouse, request);
        var expires = (DateTime)(await create.ExecuteScalarAsync(token))!;
        await using var claim = Command(transaction, """
            INSERT INTO inventory_egais_reserved_mark(reservation_id, code)
            SELECT $1, code FROM unnest($2::text[]) AS marks(code);
            """, reservation, scans.Select(scan => scan.Code).ToArray());
        await claim.ExecuteNonQueryAsync(token);
        return expires;
    }

    private static async Task RequireEgaisMarkCountAsync(NpgsqlTransaction transaction, SaleLineData[] lines,
        (string Code, Guid? Product)[] scans, CancellationToken token)
    {
        await using var query = Command(transaction, """
            SELECT id FROM inventory_product WHERE id = ANY($1) AND requires_egais_mark;
            """, lines.Select(line => line.Product).ToArray());
        await using var rows = await query.ExecuteReaderAsync(token);
        var counts = scans.ToLookup(scan => scan.Product!.Value);
        var assigned = 0;
        var quantities = lines.ToDictionary(line => line.Product, line => line.Quantity);
        while (await rows.ReadAsync(token))
        {
            var product = rows.GetGuid(0);
            var scanned = counts[product].Count();
            if (quantities[product] != scanned * 1000)
            {
                throw Invalid("Scan one EGAIS mark for each unit of every marked product.");
            }
            assigned += scanned;
        }
        if (assigned != scans.Length)
        {
            throw Invalid("An EGAIS mark was assigned to a product outside the marked receipt lines.");
        }
    }

    private sealed record EgaisReservation(byte[] Request, DateTime ExpiresAt, bool Active, bool SendingStarted);
}

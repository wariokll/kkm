using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

public sealed record EgaisWriteOffSelection(long LotId, long QuantityMilli, string[] Marks);
public sealed record EgaisWriteOffAllocation(EgaisWriteOffSelection Selection, Guid ReceiptId, string WaybillLine, string Form2);

public interface IInventoryEgaisWriteOffs
{
    Task<IReadOnlyList<EgaisWriteOffAllocation>> ReserveAsync(NpgsqlTransaction transaction, Guid id, Guid warehouse,
        string participant, IReadOnlyList<EgaisWriteOffSelection> selections, CancellationToken token);
    Task ReleaseAsync(NpgsqlTransaction transaction, Guid id, CancellationToken token);
    Task<DocumentReply> PostAsync(NpgsqlTransaction transaction, Guid id, Guid actor, byte[] request, CancellationToken token);
}

internal sealed partial class PostgresInventory : IInventoryEgaisWriteOffs
{
    private static async Task InitializeEgaisWriteOffsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 27;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }
        await using var migration = Command(transaction, """
            CREATE TABLE inventory_egais_write_off_claim (
                document_id uuid NOT NULL,
                lot_id bigint NOT NULL REFERENCES inventory_lot(id),
                quantity_milli bigint NOT NULL CHECK(quantity_milli > 0),
                PRIMARY KEY (document_id, lot_id)
            );
            CREATE INDEX inventory_egais_write_off_lot ON inventory_egais_write_off_claim(lot_id);
            CREATE TABLE inventory_egais_write_off_mark (
                code text PRIMARY KEY REFERENCES inventory_egais_mark(code),
                document_id uuid NOT NULL,
                lot_id bigint NOT NULL REFERENCES inventory_lot(id),
                posted_document_id uuid REFERENCES inventory_document(id),
                CHECK (posted_document_id IS NULL OR posted_document_id = document_id)
            );
            CREATE INDEX inventory_egais_write_off_mark_document ON inventory_egais_write_off_mark(document_id, lot_id);
            CREATE TABLE inventory_egais_write_off_posted(document_id uuid PRIMARY KEY REFERENCES inventory_document(id));
            INSERT INTO inventory_schema VALUES (27);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    async Task<IReadOnlyList<EgaisWriteOffAllocation>> IInventoryEgaisWriteOffs.ReserveAsync(NpgsqlTransaction transaction, Guid id,
        Guid warehouse, string participant, IReadOnlyList<EgaisWriteOffSelection> selections, CancellationToken token)
    {
        await LockEgaisWriteOffInventoryAsync(transaction, token);
        await using var collision = Command(transaction, "SELECT 1 FROM inventory_document WHERE id = $1;", id);
        if (await collision.ExecuteScalarAsync(token) is not null)
        {
            throw Failure(StatusCode.AlreadyExists, "This ID already belongs to a stock document.");
        }

        var choices = selections.ToDictionary(line => line.LotId);
        await using var read = Command(transaction, """
            SELECT l.id, l.receipt_id, l.egais_waybill_line, l.egais_form2_id, l.product_id,
                COALESCE((SELECT sum(quantity_milli) FROM inventory_movement WHERE lot_id = l.id), 0)
                    - COALESCE((SELECT sum(quantity_milli) FROM inventory_egais_write_off_claim WHERE lot_id = l.id), 0),
                p.requires_egais_mark OR EXISTS (SELECT 1 FROM inventory_egais_mark m
                    WHERE m.receipt_id = l.receipt_id AND m.waybill_line = l.egais_waybill_line)
            FROM inventory_lot l JOIN inventory_product p ON p.id = l.product_id
            WHERE l.warehouse_id = $1 AND l.id = ANY($2) AND l.egais_registration_id IS NOT NULL;
            """, warehouse, choices.Keys.ToArray());
        var allocations = new List<EgaisWriteOffAllocation>();
        var items = new List<SaleLineData>();
        var products = new Dictionary<long, Guid>();
        await using (var rows = await read.ExecuteReaderAsync(token))
        {
            while (await rows.ReadAsync(token))
            {
                var selection = choices[rows.GetInt64(0)];
                if (rows.GetDecimal(5) < selection.QuantityMilli)
                {
                    throw Failure(StatusCode.FailedPrecondition, "The selected lot has insufficient unreserved stock.");
                }
                if (rows.GetBoolean(6) ? selection.Marks.Length * 1000L != selection.QuantityMilli : selection.Marks.Length != 0)
                {
                    throw Failure(StatusCode.InvalidArgument, "Specify one mark per bottle for marked lots and a quantity for unmarked lots.");
                }
                products.Add(selection.LotId, rows.GetGuid(4));
                items.Add(new SaleLineData(rows.GetGuid(4), selection.QuantityMilli));
                allocations.Add(new EgaisWriteOffAllocation(selection, rows.GetGuid(1), rows.GetString(2), rows.GetString(3)));
            }
        }
        if (allocations.Count != selections.Count)
        {
            throw Failure(StatusCode.FailedPrecondition, "Every lot must have EGAIS provenance in the selected warehouse.");
        }
        await CheckStockLinesAsync(transaction, warehouse, items.ToArray(), token);

        var marked = allocations.SelectMany(line => line.Selection.Marks.Select(mark => (Code: mark, Allocation: line)))
            .ToDictionary(item => item.Code, item => item.Allocation, StringComparer.Ordinal);
        if (marked.Count != 0)
        {
            var status = await ReadEgaisMarksAsync(transaction, warehouse,
                marked.Select(item => (item.Key, (Guid?)products[item.Value.Selection.LotId])).ToArray(), Guid.Empty, token);
            if (status.Marks.Any(mark => mark.Status != EgaisMarkStatus.Available || mark.ParticipantId != participant))
            {
                throw Failure(StatusCode.FailedPrecondition, "A mark is unavailable for this warehouse or participant.");
            }
            await using var source = Command(transaction, """
                SELECT code, receipt_id, waybill_line FROM inventory_egais_mark WHERE code = ANY($1);
                """, (object)marked.Keys.ToArray());
            await using var rows = await source.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token))
            {
                var line = marked[rows.GetString(0)];
                if (line.ReceiptId != rows.GetGuid(1) || line.WaybillLine != rows.GetString(2))
                {
                    throw Failure(StatusCode.FailedPrecondition, "A mark must belong to the selected lot's original EGAIS position.");
                }
            }
        }
        foreach (var line in selections)
        {
            await using var reserve = Command(transaction, """
                WITH claim AS (
                    INSERT INTO inventory_egais_write_off_claim(document_id, lot_id, quantity_milli) VALUES ($1, $2, $3)
                    RETURNING document_id, lot_id
                )
                INSERT INTO inventory_egais_write_off_mark(document_id, lot_id, code)
                SELECT claim.document_id, claim.lot_id, mark.code FROM claim CROSS JOIN unnest($4) AS mark(code);
                """, id, line.LotId, line.QuantityMilli, line.Marks);
            await reserve.ExecuteNonQueryAsync(token);
        }
        return allocations;
    }

    async Task IInventoryEgaisWriteOffs.ReleaseAsync(NpgsqlTransaction transaction, Guid id, CancellationToken token)
    {
        await LockEgaisWriteOffInventoryAsync(transaction, token);
        await using var release = Command(transaction, """
            WITH released AS (DELETE FROM inventory_egais_write_off_claim WHERE document_id = $1)
            DELETE FROM inventory_egais_write_off_mark WHERE document_id = $1 AND posted_document_id IS NULL;
            """, id);
        await release.ExecuteNonQueryAsync(token);
    }

    async Task<DocumentReply> IInventoryEgaisWriteOffs.PostAsync(NpgsqlTransaction transaction, Guid id, Guid actor, byte[] request,
        CancellationToken token)
    {
        await LockEgaisWriteOffInventoryAsync(transaction, token);
        return await PostInTransactionAsync(transaction, actor, id, "write_off", request, null, null, async inner =>
        {
            var allocations = new List<(long Lot, long Quantity)>();
            await using (var take = Command(inner, """
                DELETE FROM inventory_egais_write_off_claim WHERE document_id = $1 RETURNING lot_id, quantity_milli;
                """, id))
            await using (var rows = await take.ExecuteReaderAsync(token))
            {
                while (await rows.ReadAsync(token))
                {
                    allocations.Add((rows.GetInt64(0), rows.GetInt64(1)));
                }
            }
            if (allocations.Count == 0)
            {
                throw Failure(StatusCode.FailedPrecondition, "The EGAIS write-off has no reserved stock.");
            }
            foreach (var item in allocations)
            {
                await AddMovementAsync(inner, id, item.Lot, -item.Quantity, token, identifiedEgaisSale: true);
            }
            await using var post = Command(inner, """
                WITH retired AS (UPDATE inventory_egais_write_off_mark SET posted_document_id = $1 WHERE document_id = $1)
                INSERT INTO inventory_egais_write_off_posted(document_id) VALUES ($1);
                """, id);
            await post.ExecuteNonQueryAsync(token);
        }, token, egaisWriteOff: true);
    }

    private static async Task LockEgaisWriteOffInventoryAsync(NpgsqlTransaction transaction, CancellationToken token)
    {
        await using var gate = Command(transaction, LockWrites);
        await gate.ExecuteNonQueryAsync(token);
    }
}

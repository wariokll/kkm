using Google.Protobuf;
using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

public sealed record EgaisLotReference(string RegistrationId, string Form2, string AlcoholCode, string WaybillLine);
public sealed record EgaisStockBalance(Guid ReceiptId, string WaybillLine, string Form2, string AlcoholCode, long QuantityMilli);
public sealed record EgaisReceiptMarks(string WaybillLine, Guid ProductId, string[] Codes, bool NeedsReview);

public interface IInventoryEgaisReceipts
{
    Task<DocumentReply> PostAsync(NpgsqlTransaction transaction, Guid actor, PostReceiptRequest request,
        IReadOnlyList<EgaisLotReference> references, CancellationToken token);
    Task CheckWarehousesAsync(NpgsqlTransaction transaction, Guid[] warehouses, CancellationToken token);
    Task<IReadOnlyList<EgaisStockBalance>> ReadBalancesAsync(NpgsqlTransaction transaction, Guid[] warehouses, CancellationToken token);
    Task RecordMarksAsync(NpgsqlTransaction transaction, Guid receipt, string participant, IReadOnlyList<EgaisReceiptMarks> positions,
        bool historical, CancellationToken token);
}

internal sealed partial class PostgresInventory
{
    async Task IInventoryEgaisReceipts.CheckWarehousesAsync(NpgsqlTransaction transaction, Guid[] warehouses, CancellationToken token)
    {
        await using var query = Command(transaction, "SELECT count(*) FROM inventory_warehouse WHERE id = ANY($1);", (object)warehouses);
        if ((long)(await query.ExecuteScalarAsync(token))! != warehouses.Length)
        {
            throw Failure(StatusCode.NotFound, "A warehouse does not exist.");
        }
    }

    async Task<IReadOnlyList<EgaisStockBalance>> IInventoryEgaisReceipts.ReadBalancesAsync(NpgsqlTransaction transaction, Guid[] warehouses,
        CancellationToken token)
    {
        await using var query = Command(transaction, """
            SELECT l.receipt_id, l.egais_waybill_line, l.egais_form2_id, l.egais_alcohol_code, sum(m.quantity_milli)::bigint
            FROM inventory_lot l JOIN inventory_movement m ON m.lot_id = l.id
            WHERE l.warehouse_id = ANY($1) AND l.egais_registration_id IS NOT NULL
            GROUP BY l.receipt_id, l.egais_waybill_line, l.egais_form2_id, l.egais_alcohol_code;
            """, (object)warehouses);
        await using var rows = await query.ExecuteReaderAsync(token);
        var balances = new List<EgaisStockBalance>();
        while (await rows.ReadAsync(token))
        {
            balances.Add(new EgaisStockBalance(rows.GetGuid(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetInt64(4)));
        }
        return balances;
    }

    // EGAIS acceptance attaches the source-line reference to every original lot. A plain
    // supplier return or reversal cannot update the accepted waybill/marks. Do not blanket-
    // block transfers of the SKU: their document ID is not the original receipt ID.
    private static async Task RequireNotEgaisIntakeAsync(NpgsqlTransaction transaction, Guid original, CancellationToken token)
    {
        await using var find = Command(transaction, """
            SELECT 1 FROM inventory_movement m JOIN inventory_lot lot ON lot.id = m.lot_id
            WHERE m.document_id = $1 AND lot.receipt_id = $1 AND lot.egais_registration_id IS NOT NULL LIMIT 1;
            """, original);
        if (await find.ExecuteScalarAsync(token) is not null)
            throw Failure(StatusCode.FailedPrecondition, "An accepted EGAIS receipt cannot be changed by an ordinary reversal or supplier return.");
    }

    private static async Task InitializeEgaisLotsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 19;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }
        await using var schema = Command(transaction, """
            ALTER TABLE inventory_lot
                ADD COLUMN egais_registration_id text,
                ADD COLUMN egais_form2_id text,
                ADD COLUMN egais_alcohol_code text,
                ADD COLUMN egais_waybill_line text;
            INSERT INTO inventory_schema VALUES (19);
            """);
        await schema.ExecuteNonQueryAsync();
    }

    async Task<DocumentReply> IInventoryEgaisReceipts.PostAsync(NpgsqlTransaction transaction, Guid actor, PostReceiptRequest request,
        IReadOnlyList<EgaisLotReference> references, CancellationToken token)
    {
        if (request.Lines.Count is < 1 or > 1000 || request.Lines.Count != references.Count)
        {
            throw Invalid("A regulatory receipt must contain a reference for each incoming line.");
        }
        var id = RequiredId(request.DocumentId, "document_id");
        var warehouse = RequiredId(request.WarehouseId, "warehouse_id");
        var supplier = RequiredId(request.SupplierId, "supplier_id");
        var lines = request.Lines.Select(StockService.ReadReceiptLine).ToArray();
        await using var gate = Command(transaction, LockWrites);
        await gate.ExecuteNonQueryAsync(token);
        return await PostInTransactionAsync(transaction, actor, id, "receipt", request.ToByteArray(), null, supplier,
            async inner =>
            {
                await ApplyReceiptAsync(inner, id, warehouse, lines, references, token);
                await using var classify = Command(inner, """
                    UPDATE inventory_product SET egais_alcohol = true WHERE id = ANY($1) AND NOT egais_alcohol;
                    """, lines.Select(line => line.Item.Product).Distinct().ToArray());
                await classify.ExecuteNonQueryAsync(token);
            }, token);
    }
}

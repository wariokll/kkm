using Google.Protobuf;
using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;
using Retail.Marking;

namespace Retail.Inventory;

public sealed record MarkingReceiptLotInput(ReceiptLine Line, int SourceLine, IReadOnlyList<string> Identities, string ProductionBatchNumber);
public sealed record MarkingReceiptInput(Guid Id, Guid Warehouse, Guid Supplier, string ExternalId, int Group, byte[] Request);

public interface IInventoryMarkingReceipts
{
    Task<DocumentReply?> ReadReplayAsync(MarkingReceiptInput receipt, CancellationToken token);
    Task<DocumentReply> PostAsync(Guid actor, MarkingReceiptInput receipt, string supplierInn,
        IReadOnlyList<MarkingReceiptLotInput> lots, CancellationToken token);
}

internal sealed partial class PostgresInventory : IInventoryMarkingReceipts
{
    private static async Task InitializeMarkingReceiptsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 34;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }
        await using var schema = Command(transaction, """
            CREATE TABLE inventory_marking_receipt (
                document_id uuid PRIMARY KEY REFERENCES inventory_document(id),
                external_id text COLLATE "C" NOT NULL UNIQUE,
                request bytea NOT NULL
            );
            CREATE TABLE inventory_marking_receipt_lot (
                lot_id bigint PRIMARY KEY REFERENCES inventory_lot(id),
                document_id uuid NOT NULL REFERENCES inventory_marking_receipt(document_id),
                source_line integer NOT NULL CHECK (source_line > 0)
            );
            CREATE TABLE inventory_marking_received_code (
                identity text COLLATE "C" PRIMARY KEY,
                lot_id bigint NOT NULL REFERENCES inventory_marking_receipt_lot(lot_id)
            );
            INSERT INTO inventory_schema VALUES (34);
            """);
        await schema.ExecuteNonQueryAsync();
    }

    private static async Task InitializeMarkingReceiptBatchesAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 35;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }
        await using var migrate = Command(transaction, """
            ALTER TABLE inventory_marking_receipt_lot ADD COLUMN production_batch_number text COLLATE "C" NOT NULL DEFAULT '';
            INSERT INTO inventory_schema VALUES (35);
            """);
        await migrate.ExecuteNonQueryAsync();
    }

    async Task<DocumentReply?> IInventoryMarkingReceipts.ReadReplayAsync(MarkingReceiptInput receipt, CancellationToken token)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        return await ReadMarkingReceiptReplayAsync(connection, null, receipt, token);
    }

    Task<DocumentReply> IInventoryMarkingReceipts.PostAsync(Guid actor, MarkingReceiptInput receipt, string supplierInn,
        IReadOnlyList<MarkingReceiptLotInput> lots, CancellationToken token) =>
        WriteAsync(async transaction =>
        {
            if (await ReadMarkingReceiptReplayAsync(transaction.Connection!, transaction, receipt, token) is { } duplicate)
            {
                return duplicate;
            }
            await using var occupied = Command(transaction, "SELECT 1 FROM inventory_document WHERE id = $1;", receipt.Id);
            if (await occupied.ExecuteScalarAsync(token) is not null)
            {
                throw Failure(StatusCode.AlreadyExists, "The receipt identifier already belongs to another document.");
            }
            await using var supplier = Command(transaction, """
                SELECT 1 FROM inventory_counterparty WHERE id = $1 AND supplier AND tax_id = $2;
                """, receipt.Supplier, supplierInn);
            if (await supplier.ExecuteScalarAsync(token) is null)
            {
                throw Failure(StatusCode.FailedPrecondition, "The supplier must have the INN from the accepted UTD.");
            }

            var incoming = lots.Select(lot => StockService.ReadReceiptLine(lot.Line)).ToArray();
            await CheckStockLinesAsync(transaction, receipt.Warehouse, incoming.Select(line => line.Item).ToArray(), token);
            await CheckMarkingReceiptProductsAsync(transaction, receipt.Group, lots, token);
            var codes = lots.SelectMany(lot => lot.Identities).ToArray();
            await using var used = Command(transaction, """
                SELECT 1 FROM inventory_marking_received_code WHERE identity = ANY($1)
                UNION ALL SELECT 1 FROM inventory_marked_sale_code WHERE identity = ANY($1)
                UNION ALL SELECT 1 FROM inventory_marking_write_off_code WHERE identity = ANY($1) LIMIT 1;
                """, (object)codes);
            if (await used.ExecuteScalarAsync(token) is not null)
            {
                throw Failure(StatusCode.FailedPrecondition, "A package is already recorded in inventory, sold or reserved.");
            }

            var document = new PostReceiptRequest
            {
                DocumentId = receipt.Id.ToString(), WarehouseId = receipt.Warehouse.ToString(), SupplierId = receipt.Supplier.ToString()
            };
            document.Lines.AddRange(lots.Select(lot => lot.Line));
            return await PostInTransactionAsync(transaction, actor, receipt.Id, "receipt", document.ToByteArray(), null,
                receipt.Supplier, async transaction =>
                {
                    await using var link = Command(transaction, """
                        INSERT INTO inventory_marking_receipt(document_id, external_id, request) VALUES ($1, $2, $3);
                        """, receipt.Id, receipt.ExternalId, receipt.Request);
                    await link.ExecuteNonQueryAsync(token);
                    for (var index = 0; index < incoming.Length; index++)
                    {
                        var line = incoming[index];
                        var lot = await CreateLotAsync(transaction, receipt.Id, receipt.Warehouse, line.Item.Product,
                            line.UnitCost, line.Expiration, token);
                        await AddMovementAsync(transaction, receipt.Id, lot, line.Item.Quantity, token);
                        await using var track = Command(transaction, """
                            WITH traced AS (
                                INSERT INTO inventory_marking_receipt_lot(lot_id, document_id, source_line, production_batch_number)
                                VALUES ($1, $2, $3, $5) RETURNING lot_id
                            )
                            INSERT INTO inventory_marking_received_code(identity, lot_id)
                            SELECT unnest($4::text[]), traced.lot_id FROM traced;
                            """, lot, receipt.Id, lots[index].SourceLine, lots[index].Identities.ToArray(), lots[index].ProductionBatchNumber);
                        await track.ExecuteNonQueryAsync(token);
                    }
                }, token);
        }, token);

    private static async Task<DocumentReply?> ReadMarkingReceiptReplayAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        MarkingReceiptInput receipt, CancellationToken token)
    {
        await using var query = new NpgsqlCommand("""
            SELECT document_id, request FROM inventory_marking_receipt WHERE document_id = $1 OR external_id = $2;
            """, connection, transaction);
        query.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = receipt.Id });
        query.Parameters.Add(new NpgsqlParameter<string> { TypedValue = receipt.ExternalId });
        await using var row = await query.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
        {
            return null;
        }
        if (row.GetGuid(0) != receipt.Id || !row.GetFieldValue<byte[]>(1).AsSpan().SequenceEqual(receipt.Request))
        {
            throw Failure(StatusCode.AlreadyExists, "The UTD or receipt identifier has already been used with different data.");
        }
        return new DocumentReply { DocumentId = receipt.Id.ToString(), Duplicate = true };
    }

    private static async Task CheckMarkingReceiptProductsAsync(NpgsqlTransaction transaction, int group,
        IReadOnlyList<MarkingReceiptLotInput> lots, CancellationToken token)
    {
        var selected = lots.ToLookup(lot => Guid.Parse(lot.Line.ProductId));
        await using var query = Command(transaction, """
            SELECT p.id, ARRAY(SELECT barcode FROM inventory_product_barcode WHERE product_id = p.id)
            FROM inventory_product p WHERE p.id = ANY($1) AND p.marking_group_id = $2 AND p.quantity_kind = 1
                AND NOT p.requires_egais_mark AND NOT p.egais_alcohol AND p.alcohol_kind = '';
            """, selected.Select(item => item.Key).ToArray(), group);
        await using var rows = await query.ExecuteReaderAsync(token);
        var count = 0;
        while (await rows.ReadAsync(token))
        {
            count++;
            var barcodes = rows.GetFieldValue<string[]>(1);
            if (selected[rows.GetGuid(0)].SelectMany(lot => lot.Identities).Any(identity =>
                !barcodes.Any(barcode => MarkingDataMatrix.MatchesGtin(barcode, identity.Substring(2, 14)))))
            {
                throw Failure(StatusCode.FailedPrecondition, "The selected product barcode must match the scanned GTIN.");
            }
        }
        if (count != selected.Count)
        {
            throw Failure(StatusCode.FailedPrecondition, "The UTD lines must correspond to whole-package products in this group.");
        }
    }

    private static async Task<Dictionary<string, ReceivedMarkingCode>> ReadReceivedCodesAsync(NpgsqlTransaction transaction,
        string[] identities, CancellationToken token, Guid? soldOn = null)
    {
        await using var query = Command(transaction, """
            SELECT code.identity, lot.id, lot.product_id, lot.warehouse_id
            FROM inventory_marking_received_code code JOIN inventory_lot lot ON lot.id = code.lot_id
            WHERE code.identity = ANY($1) AND ($2 = '' OR EXISTS (
                SELECT 1 FROM inventory_movement movement WHERE movement.lot_id = lot.id
                    AND movement.document_id = NULLIF($2, '')::uuid AND movement.quantity_milli < 0
            ));
            """, identities, soldOn?.ToString() ?? "");
        var codes = new Dictionary<string, ReceivedMarkingCode>(StringComparer.Ordinal);
        await using var rows = await query.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            codes.Add(rows.GetString(0), new ReceivedMarkingCode(rows.GetInt64(1), rows.GetGuid(2), rows.GetGuid(3)));
        }
        return codes;
    }

    private sealed record ReceivedMarkingCode(long Lot, Guid Product, Guid Warehouse);
}

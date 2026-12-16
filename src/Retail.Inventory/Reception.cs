using Google.Protobuf;
using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;
using Retail.Reception.V1;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeReceptionAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 36;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var migration = Command(transaction, """
            CREATE TABLE inventory_reception (
                position bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                id uuid NOT NULL UNIQUE,
                supplier_id uuid NOT NULL REFERENCES inventory_counterparty(id),
                warehouse_id uuid NOT NULL REFERENCES inventory_warehouse(id),
                supplier_reference text NOT NULL,
                simulation boolean NOT NULL,
                request bytea NOT NULL,
                stock_document_id uuid UNIQUE REFERENCES inventory_document(id),
                UNIQUE (supplier_id, supplier_reference, simulation),
                CHECK (NOT simulation OR stock_document_id IS NULL)
            );
            CREATE TABLE inventory_reception_product (
                supplier_id uuid NOT NULL REFERENCES inventory_counterparty(id),
                supplier_sku text NOT NULL,
                product_id uuid NOT NULL REFERENCES inventory_product(id),
                PRIMARY KEY (supplier_id, supplier_sku)
            );
            INSERT INTO inventory_schema VALUES (36);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    public Task<ReceptionRecord> SubmitReceptionAsync(Guid actor, SubmitInvoiceRequest request, CancellationToken token) =>
        WriteAsync(async transaction =>
        {
            var id = Guid.Parse(request.Id);
            var supplier = Guid.Parse(request.SupplierId);
            var warehouse = Guid.Parse(request.WarehouseId);
            var requestBytes = request.ToByteArray();
            await CheckCounterpartyRoleAsync(transaction, supplier, "receipt", token);
            await using var exists = Command(transaction, "SELECT 1 FROM inventory_warehouse WHERE id = $1;", warehouse);
            if (await exists.ExecuteScalarAsync(token) is null)
            {
                throw Failure(StatusCode.NotFound, "The reception warehouse does not exist.");
            }

            await using var insert = Command(transaction, """
                INSERT INTO inventory_reception (id, supplier_id, warehouse_id, supplier_reference, simulation, request)
                VALUES ($1, $2, $3, $4, $5, $6)
                ON CONFLICT DO NOTHING RETURNING position;
                """, id, supplier, warehouse, request.SupplierReference, request.Simulation, requestBytes);
            if (await insert.ExecuteScalarAsync(token) is long position)
            {
                await audit.AppendAsync(transaction, actor, "reception.invoice_received", id, token);
                return DescribeReception(request, position, null);
            }

            await using var lookup = Command(transaction, """
                SELECT r.position, r.stock_document_id, r.request,
                    EXISTS (SELECT 1 FROM inventory_document d WHERE d.reverses = r.stock_document_id)
                FROM inventory_reception r WHERE r.id = $1;
                """, id);
            await using var row = await lookup.ExecuteReaderAsync(token);
            if (!await row.ReadAsync(token) || !row.GetFieldValue<byte[]>(2).AsSpan().SequenceEqual(requestBytes))
            {
                throw Failure(StatusCode.AlreadyExists, "The invoice ID or supplier reference is already registered.");
            }
            return DescribeReception(request, row.GetInt64(0), row.IsDBNull(1) ? null : row.GetGuid(1), row.GetBoolean(3));
        }, token);

    public Task<MapSupplierProductRequest> MapReceptionProductAsync(Guid actor, Guid supplier, string sku,
        Guid product, CancellationToken token) => WriteAsync(async transaction =>
    {
        await CheckCounterpartyRoleAsync(transaction, supplier, "receipt", token);
        await using var lookup = Command(transaction, "SELECT 1 FROM inventory_product WHERE id = $1;", product);
        if (await lookup.ExecuteScalarAsync(token) is null)
        {
            throw Failure(StatusCode.NotFound, "The mapped product does not exist.");
        }

        // Do not silently overwrite an operator's mapping on import or on a repeated command.
        await using var insert = Command(transaction, """
            INSERT INTO inventory_reception_product (supplier_id, supplier_sku, product_id)
            VALUES ($1, $2, $3) ON CONFLICT DO NOTHING;
            """, supplier, sku, product);
        if (await insert.ExecuteNonQueryAsync(token) == 1)
        {
            await audit.AppendAsync(transaction, actor, "reception.supplier_product_mapped", product, token);
        }
        else
        {
            await using var existing = Command(transaction, """
                SELECT product_id FROM inventory_reception_product WHERE supplier_id = $1 AND supplier_sku = $2;
                """, supplier, sku);
            if (await existing.ExecuteScalarAsync(token) is not Guid mapped || mapped != product)
            {
                throw Failure(StatusCode.AlreadyExists, "The supplier item already maps to a different product.");
            }
        }

        return new MapSupplierProductRequest { SupplierId = supplier.ToString(), SupplierSku = sku, ProductId = product.ToString() };
    }, token);

    public async Task<ReceptionRecord> GetReceptionAsync(Guid id, CancellationToken token)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.position, r.stock_document_id, r.request,
                EXISTS (SELECT 1 FROM inventory_document d WHERE d.reverses = r.stock_document_id)
            FROM inventory_reception r WHERE r.id = $1;
            """;
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        ReceptionRecord receipt;
        await using (var row = await command.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token))
            {
                throw Failure(StatusCode.NotFound, "The invoice was not found.");
            }
            receipt = ReadReception(row);
        }
        await using var mappings = connection.CreateCommand();
        mappings.CommandText = """
            SELECT supplier_sku, product_id FROM inventory_reception_product
            WHERE supplier_id = $1 AND supplier_sku = ANY($2);
            """;
        mappings.Parameters.Add(new NpgsqlParameter { Value = Guid.Parse(receipt.SupplierId) });
        mappings.Parameters.Add(new NpgsqlParameter { Value = receipt.Lines.Select(line => line.SupplierSku).Distinct().ToArray() });
        await using var products = await mappings.ExecuteReaderAsync(token);
        while (await products.ReadAsync(token))
        {
            receipt.ProductIds.Add(products.GetString(0), products.GetGuid(1).ToString());
        }
        return receipt;
    }

    public async Task<ListReceiptsReply> ListReceptionAsync(long cursor, int pageSize, CancellationToken token)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.position, r.stock_document_id, r.request,
                EXISTS (SELECT 1 FROM inventory_document d WHERE d.reverses = r.stock_document_id)
            FROM inventory_reception r WHERE r.position > $1 ORDER BY r.position LIMIT $2;
            """;
        command.Parameters.Add(new NpgsqlParameter { Value = cursor });
        command.Parameters.Add(new NpgsqlParameter { Value = pageSize + 1 });
        await using var rows = await command.ExecuteReaderAsync(token);
        var result = new ListReceiptsReply { NextPosition = (ulong)cursor };
        while (await rows.ReadAsync(token))
        {
            if (result.Receipts.Count == pageSize)
            {
                result.HasMore = true;
                break;
            }
            var receipt = ReadReception(rows);
            receipt.Lines.Clear();
            result.Receipts.Add(receipt);
            result.NextPosition = (ulong)rows.GetInt64(0);
        }
        return result;
    }

    public Task<ReceptionRecord> PostReceptionAsync(Guid actor, Guid id, CancellationToken token) =>
        WriteAsync(async transaction =>
        {
            SubmitInvoiceRequest request;
            long position;
            await using (var find = Command(transaction, """
                SELECT r.position, r.stock_document_id, r.request,
                    EXISTS (SELECT 1 FROM inventory_document d WHERE d.reverses = r.stock_document_id)
                FROM inventory_reception r WHERE r.id = $1;
                """, id))
            await using (var row = await find.ExecuteReaderAsync(token))
            {
                if (!await row.ReadAsync(token))
                {
                    throw Failure(StatusCode.NotFound, "The invoice was not found.");
                }
                request = SubmitInvoiceRequest.Parser.ParseFrom(row.GetFieldValue<byte[]>(2));
                position = row.GetInt64(0);
                if (!row.IsDBNull(1))
                {
                    return DescribeReception(request, position, row.GetGuid(1), row.GetBoolean(3));
                }
            }

            if (request.Simulation || request.Lines.Any(line => line.RegulatorySystems.Count != 0))
            {
                throw Failure(StatusCode.FailedPrecondition, "Simulated and regulated invoices cannot be posted through this workflow.");
            }
            var supplier = Guid.Parse(request.SupplierId);
            var warehouse = Guid.Parse(request.WarehouseId);
            var stock = new PostReceiptRequest
            {
                DocumentId = id.ToString(),
                SupplierId = request.SupplierId,
                WarehouseId = request.WarehouseId
            };
            foreach (var line in request.Lines)
            {
                await using var lookup = Command(transaction, """
                    SELECT p.id, p.egais_alcohol OR p.requires_egais_mark OR p.requires_marking OR p.marking_group_id > 0
                    FROM inventory_reception_product m JOIN inventory_product p ON p.id = m.product_id
                    WHERE m.supplier_id = $1 AND m.supplier_sku = $2;
                    """, supplier, line.SupplierSku);
                await using var row = await lookup.ExecuteReaderAsync(token);
                if (!await row.ReadAsync(token))
                {
                    throw Failure(StatusCode.FailedPrecondition, "At least one supplier item does not map to the product catalog.");
                }
                if (row.GetBoolean(1))
                {
                    throw Failure(StatusCode.FailedPrecondition, "A mapped product requires the regulated reception workflow.");
                }
                stock.Lines.Add(new ReceiptLine
                {
                    ProductId = row.GetGuid(0).ToString(),
                    QuantityMilli = line.QuantityMilli,
                    UnitCostKopecks = line.UnitCostKopecks,
                    ExpirationDate = line.ExpirationDate
                });
            }

            if (stock.Lines.Select(line => line.ProductId).Distinct(StringComparer.Ordinal).Count() != stock.Lines.Count)
            {
                throw Failure(StatusCode.FailedPrecondition, "Multiple invoice lines map to the same product; operator review is required.");
            }

            var lines = stock.Lines.Select(StockService.ReadReceiptLine).ToArray();
            await PostInTransactionAsync(transaction, actor, id, "receipt", stock.ToByteArray(), null, supplier,
                tx => ApplyReceiptAsync(tx, id, warehouse, lines, null, token), token);
            await using var posted = Command(transaction,
                "UPDATE inventory_reception SET stock_document_id = $1 WHERE id = $1;", id);
            await posted.ExecuteNonQueryAsync(token);
            await audit.AppendAsync(transaction, actor, "reception.invoice_posted", id, token);
            return DescribeReception(request, position, id);
        }, token);

    private static ReceptionRecord ReadReception(NpgsqlDataReader row) => DescribeReception(
        SubmitInvoiceRequest.Parser.ParseFrom(row.GetFieldValue<byte[]>(2)), row.GetInt64(0),
        row.IsDBNull(1) ? null : row.GetGuid(1), row.GetBoolean(3));

    private static ReceptionRecord DescribeReception(SubmitInvoiceRequest request, long position, Guid? stockDocument, bool reversed = false)
    {
        string RegulatoryStatus(RegulatorySystem system) => request.Lines.Any(line => line.RegulatorySystems.Contains(system))
            ? request.Simulation ? "simulated" : "manual_review_required"
            : "not_required";
        var result = new ReceptionRecord
        {
            Id = request.Id,
            Position = (ulong)position,
            SupplierReference = request.SupplierReference,
            SupplierDocumentNumber = request.SupplierDocumentNumber,
            WarehouseId = request.WarehouseId,
            SupplierId = request.SupplierId,
            StockDocumentId = stockDocument?.ToString() ?? "",
            Status = stockDocument is null ? "pending" : reversed ? "reversed" : "posted",
            EdoStatus = request.Simulation ? "simulated" : "unsigned_import",
            EgaisStatus = RegulatoryStatus(RegulatorySystem.Egais),
            MarkingStatus = RegulatoryStatus(RegulatorySystem.Marking),
            MercuryStatus = RegulatoryStatus(RegulatorySystem.Mercury),
            Simulation = request.Simulation
        };
        result.Lines.Add(request.Lines);
        return result;
    }
}

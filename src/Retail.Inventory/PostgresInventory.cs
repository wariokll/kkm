using System.Globalization;
using Grpc.Core;
using Npgsql;
using Retail.Audit;
using Retail.Inventory.V1;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory(NpgsqlDataSource dataSource, PostgresAuditJournal audit, MarkedSaleExpiry markedSaleExpiry) : IInventoryEgaisReceipts
{
    private readonly NpgsqlDataSource _dataSource = dataSource;
    internal const string LockWrites = "SELECT pg_advisory_xact_lock(18750, 1);";

    public Task InitializeAsync() => WriteAsync(async transaction =>
    {
        await InventorySchema.CheckSupportedAsync(transaction);
        await using var schema = Command(transaction, """
            CREATE TABLE IF NOT EXISTS inventory_schema (
                version integer PRIMARY KEY
            );
            """);
        await schema.ExecuteNonQueryAsync();
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 1;");
        if (await check.ExecuteScalarAsync() is null)
        {
            await using var migration = Command(transaction, """
                CREATE TABLE inventory_warehouse (
                    id uuid PRIMARY KEY,
                    name text NOT NULL,
                    source_system text NOT NULL,
                    source_id text NOT NULL,
                    UNIQUE (source_system, source_id)
                );
                CREATE TABLE inventory_product (LIKE inventory_warehouse INCLUDING ALL);

                CREATE TABLE inventory_document (
                    id uuid PRIMARY KEY,
                    kind text NOT NULL CHECK (kind IN ('receipt', 'sale', 'reversal')),
                    request bytea NOT NULL,
                    posted_at timestamptz NOT NULL DEFAULT clock_timestamp(),
                    reverses uuid UNIQUE REFERENCES inventory_document (id),
                    CHECK ((kind = 'reversal') = (reverses IS NOT NULL))
                );

                CREATE TABLE inventory_lot (
                    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                    receipt_id uuid NOT NULL REFERENCES inventory_document (id),
                    warehouse_id uuid NOT NULL REFERENCES inventory_warehouse (id),
                    product_id uuid NOT NULL REFERENCES inventory_product (id),
                    unit_cost_kopecks bigint NOT NULL CHECK (unit_cost_kopecks >= 0),
                    expiration_date date
                );
                CREATE INDEX inventory_lot_stock ON inventory_lot (warehouse_id, product_id, id);

                CREATE TABLE inventory_movement (
                    document_id uuid NOT NULL REFERENCES inventory_document (id),
                    lot_id bigint NOT NULL REFERENCES inventory_lot (id),
                    quantity_milli bigint NOT NULL CHECK (quantity_milli <> 0),
                    PRIMARY KEY (document_id, lot_id)
                );
                CREATE INDEX inventory_movement_lot ON inventory_movement (lot_id);

                INSERT INTO inventory_schema (version) VALUES (1);
                """);
            await migration.ExecuteNonQueryAsync();
        }

        await InitializeStockSyncAsync(transaction);
        await InitializeOrganizationDirectoryAsync(transaction);
        await InitializeProductCatalogAsync(transaction);
        await InitializeCommercialRegistryAsync(transaction);
        await InitializeReturnsAsync(transaction);
        await InitializeStockMovementsAsync(transaction);
        await InitializeInventoryCountsAsync(transaction);
        await InitializeRevaluationsAsync(transaction);
        await InitializeCatalogSyncAsync(transaction);
        await InitializeRegisterSalesAsync(transaction);
        await InitializeRegisterReturnsAsync(transaction);
        await InitializeRegisterReturnApprovalsAsync(transaction);
        await InitializePriceDiscountsAsync(transaction);
        await InitializeLoyaltyAsync(transaction);
        await InitializeBonusPaymentsAsync(transaction);
        await InitializeCardPaymentsAsync(transaction);
        await InitializeCardRefundsAsync(transaction);
        await InitializeEgaisLotsAsync(transaction);
        await InitializeEgaisMarksAsync(transaction);
        await InitializeEgaisSaleReservationsAsync(transaction);
        await InitializeEgaisSaleChequesAsync(transaction);
        await InitializeEgaisMarkSalesAsync(transaction);
        await InitializeEgaisSaleCancellationsAsync(transaction);
        await InitializeEgaisBonusPaymentsAsync(transaction);
        await InitializeEgaisReturnsAsync(transaction);
        await InitializeEgaisWriteOffsAsync(transaction);
        await InitializeEgaisChequeReviewsAsync(transaction);
        await InitializeMarkingCatalogAsync(transaction);
        await InitializeMarkedSalesAsync(transaction);
        await InitializeMarkedSaleCancellationsAsync(transaction);
        await InitializeMarkedReturnsAsync(transaction);
        await InitializeMarkingWriteOffsAsync(transaction);
        await InitializeMarkingReceiptsAsync(transaction);
        await InitializeMarkingReceiptBatchesAsync(transaction);
        await InitializeReceptionAsync(transaction);
        await InitializeCashReturnPartsAsync(transaction);
        return true;
    }, CancellationToken.None);

    public Task<DocumentReply> PostReceiptAsync(Guid actor, Guid id, Guid warehouse, Guid? supplier,
        IncomingLine[] lines, byte[] request, CancellationToken token) =>
        PostAsync(actor, id, "receipt", request, null, supplier,
            transaction => ApplyOrdinaryReceiptAsync(transaction, id, warehouse, lines, token), token);

    // The ordinary RPC applies the same category gate as supplier invoices and inventory counts.
    // EGAIS has its own validated evidence and GIS MT records the accepted package identities.
    private static async Task ApplyOrdinaryReceiptAsync(NpgsqlTransaction transaction, Guid id, Guid warehouse,
        IncomingLine[] lines, CancellationToken token)
    {
        await RequireOrdinaryStockProductsAsync(transaction, lines.Select(line => line.Item.Product), token);
        await ApplyReceiptAsync(transaction, id, warehouse, lines, null, token);
    }

    private static async Task RequireOrdinaryStockProductsAsync(NpgsqlTransaction transaction, IEnumerable<Guid> products,
        CancellationToken token)
    {
        await using var check = Command(transaction, """
            SELECT id FROM inventory_product WHERE id = ANY($1)
                AND (egais_alcohol OR requires_egais_mark OR marking_group_id > 0 OR requires_marking OR alcohol_kind <> '')
            ORDER BY id LIMIT 1;
            """, (object)products.Distinct().ToArray());
        if (await check.ExecuteScalarAsync(token) is Guid regulated)
            throw Failure(StatusCode.FailedPrecondition, $"Product {regulated} requires a specialized stock document.");
    }

    private static async Task ApplyReceiptAsync(NpgsqlTransaction transaction, Guid id, Guid warehouse, IncomingLine[] lines,
        IReadOnlyList<EgaisLotReference>? references, CancellationToken token)
    {
        await CheckStockLinesAsync(transaction, warehouse, lines.Select(line => line.Item).ToArray(), token);
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            var lot = await CreateLotAsync(transaction, id, warehouse, line.Item.Product, line.UnitCost, line.Expiration, token,
                references?[index]);
            await AddMovementAsync(transaction, id, lot, line.Item.Quantity, token);
        }
    }

    public Task<DocumentReply> PostSaleAsync(Guid actor, Guid id, Guid warehouse, Guid? customer,
        SaleLineData[] lines, byte[] request, CancellationToken token) =>
        PostAsync(actor, id, "sale", request, null, customer,
            transaction => ApplySaleAsync(transaction, id, warehouse, lines, token), token);

    private static async Task ApplySaleAsync(NpgsqlTransaction transaction, Guid id, Guid warehouse, SaleLineData[] lines,
        CancellationToken token)
    {
        await RequireSaleWithoutEgaisMarksAsync(transaction, lines, token);
        await RequireSaleWithoutPiotMarksAsync(transaction, lines, token);
        var allocations = await AllocateStockAsync(transaction, warehouse,
            lines.Select(line => new MovementLine(line, 0)).ToArray(), token);
        foreach (var allocation in allocations)
        {
            await AddMovementAsync(transaction, id, allocation.Lot, -allocation.Quantity, token);
        }
    }

    public Task<DocumentReply> ReverseAsync(Guid actor, Guid id, Guid originalId, byte[] request, CancellationToken token) =>
        PostAsync(actor, id, "reversal", request, originalId, null, async transaction =>
        {
            await RequireNotEgaisIntakeAsync(transaction, originalId, token);
            await RequireUnmarkedReturnAsync(transaction, originalId, token);
            await RequireNonCardDocumentAsync(transaction, originalId, token);
            await RequireUnmarkedReversalAsync(transaction, originalId, token);
            await using var marking = Command(transaction, "SELECT 1 FROM inventory_marking_write_off WHERE id = $1 AND accepted;", originalId);
            if (await marking.ExecuteScalarAsync(token) is not null)
            {
                throw Failure(StatusCode.FailedPrecondition, "A marking write-off requires a reversal through GIS MT.");
            }
            await using var egais = Command(transaction, "SELECT 1 FROM inventory_egais_write_off_posted WHERE document_id = $1;", originalId);
            if (await egais.ExecuteScalarAsync(token) is not null)
            {
                throw Failure(StatusCode.FailedPrecondition, "An EGAIS write-off requires a reversal through EGAIS.");
            }
            await using var affected = Command(transaction, "SELECT COALESCE(return_of, id) FROM inventory_document WHERE id = $1;", originalId);
            if (await affected.ExecuteScalarAsync(token) is Guid affectedSale)
            {
                await RequireNoPendingEgaisReturnAsync(transaction, affectedSale, id, token);
                await RequireNoPendingCashReturnAsync(transaction, affectedSale, token);
            }
            await using var reverse = Command(transaction, """
                SELECT original.lot_id, -original.quantity_milli,
                    (SELECT sum(quantity_milli) FROM inventory_movement WHERE lot_id = original.lot_id)::bigint
                FROM inventory_movement AS original WHERE original.document_id = $1;
                """, originalId);
            var movements = new List<(long Lot, long Quantity)>();
            await using (var rows = await reverse.ExecuteReaderAsync(token))
            {
                while (await rows.ReadAsync(token))
                {
                    var quantity = rows.GetInt64(1);
                    if (quantity < 0 && rows.GetInt64(2) < -quantity)
                    {
                        throw Failure(StatusCode.FailedPrecondition, "The stock needed to reverse the document is no longer available.");
                    }

                    movements.Add((rows.GetInt64(0), quantity));
                }
            }

            foreach (var movement in movements)
            {
                await AddMovementAsync(transaction, id, movement.Lot, movement.Quantity, token);
            }
            await ReverseBonusAsync(transaction, actor, id, originalId, token);
        }, token);

    public async Task<GetBalanceReply> GetBalanceAsync(Guid warehouse, Guid product, CancellationToken token)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        var lots = await ReadLotsAsync(connection, null, warehouse, product, token);
        return BuildBalance(lots);
    }

    private static GetBalanceReply BuildBalance(List<LotBalance> lots)
    {
        var result = new GetBalanceReply { QuantityMilli = lots.Sum(lot => lot.Quantity) };
        result.Lots.AddRange(lots.Select(lot => new StockLot
        {
            ReceiptDocumentId = lot.HasReceipt ? lot.OriginId.ToString() : "",
            OriginDocumentId = lot.OriginId.ToString(),
            LotId = lot.Id,
            QuantityMilli = lot.Quantity,
            UnitCostKopecks = lot.UnitCost,
            ExpirationDate = FormatDate(lot.Expiration),
            TransferredFromLotId = lot.TransferredFrom,
            EgaisRegistrationId = lot.Egais?.RegistrationId ?? "",
            EgaisForm2Id = lot.Egais?.Form2 ?? "",
            EgaisAlcoholCode = lot.Egais?.AlcoholCode ?? "",
            EgaisWaybillLine = lot.Egais?.WaybillLine ?? "",
            ProductionBatchNumber = lot.ProductionBatchNumber
        }));
        return result;
    }

    private Task<DocumentReply> PostAsync(Guid actor, Guid id, string kind, byte[] request, Guid? reverses, Guid? counterparty,
        Func<NpgsqlTransaction, Task> apply, CancellationToken token, Guid? returnOf = null) =>
        WriteAsync(transaction => PostInTransactionAsync(transaction, actor, id, kind, request, reverses,
            counterparty, apply, token, returnOf), token);

    internal async Task<DocumentReply> PostInTransactionAsync(NpgsqlTransaction transaction, Guid actor, Guid id,
        string kind, byte[] request, Guid? reverses, Guid? counterparty, Func<NpgsqlTransaction, Task> apply,
        CancellationToken token, Guid? returnOf = null, bool egaisWriteOff = false, bool markedSale = false, bool markedReturn = false,
        bool markingWriteOff = false)
    {
        await using var existing = Command(transaction,
            "SELECT kind, request FROM inventory_document WHERE id = $1;", id);
        await using (var row = await existing.ExecuteReaderAsync(token))
        {
            if (await row.ReadAsync(token))
            {
                if (row.GetString(0) != kind || !row.GetFieldValue<byte[]>(1).AsSpan().SequenceEqual(request))
                {
                    throw Failure(StatusCode.AlreadyExists, "The document ID has different content.");
                }

                return new DocumentReply { DocumentId = id.ToString(), Duplicate = true };
            }
        }

        if (reverses is { } original)
        {
            await CheckReversalAsync(transaction, original, token);
        }

        if (counterparty is { } party)
        {
            await CheckCounterpartyRoleAsync(transaction, party, kind, token);
        }

        if (returnOf is { } source)
        {
            await CheckReturnSourceAsync(transaction, source, kind, token);
        }
        await using var insert = Command(transaction, """
            INSERT INTO inventory_document (id, kind, request, reverses, counterparty_id, return_of)
            SELECT $1, $2, $3, NULLIF($4, '')::uuid,
                COALESCE(NULLIF($5, '')::uuid, (SELECT counterparty_id FROM inventory_document WHERE id = NULLIF($6, '')::uuid)),
                NULLIF($6, '')::uuid
            WHERE ($7 OR NOT EXISTS (SELECT 1 FROM inventory_egais_write_off_claim WHERE document_id = $1))
                AND ($8 OR NOT EXISTS (SELECT 1 FROM inventory_marked_sale WHERE receipt_id = $1))
                AND ($9 OR NOT EXISTS (SELECT 1 FROM inventory_marked_return WHERE receipt_id = $1))
                AND ($10 OR NOT EXISTS (SELECT 1 FROM inventory_marking_write_off WHERE id = $1))
                AND NOT EXISTS (SELECT 1 FROM inventory_marked_sale_cancellation WHERE receipt_id = $1);
            """, id, kind, request, reverses?.ToString() ?? "", counterparty?.ToString() ?? "", returnOf?.ToString() ?? "",
            egaisWriteOff, markedSale, markedReturn, markingWriteOff);
        if (await insert.ExecuteNonQueryAsync(token) != 1)
        {
            await RequireMarkedSaleNotCancelledAsync(transaction, id, token);
            throw Failure(StatusCode.AlreadyExists, "The document ID belongs to a reserved sale, return or write-off.");
        }
        await apply(transaction);
        await MarkStockChangedAsync(transaction, id, token);
        await audit.AppendAsync(transaction, actor, $"inventory.{kind}_posted", id, token);
        return new DocumentReply { DocumentId = id.ToString() };
    }

    private static async Task CheckStockLinesAsync(NpgsqlTransaction transaction, Guid warehouse, SaleLineData[] lines,
        CancellationToken token)
    {
        await using var lookup = Command(transaction, """
            SELECT EXISTS (SELECT 1 FROM inventory_warehouse WHERE id = $1),
                requested.id, product.id, COALESCE(unit.quantity_decimals, 3), requested.quantity
            FROM unnest($2::uuid[], $3::bigint[]) AS requested(id, quantity)
            LEFT JOIN inventory_product AS product ON product.id = requested.id
            LEFT JOIN inventory_measurement_unit AS unit ON unit.id = product.unit_id
            ORDER BY product.id NULLS FIRST;
            """, warehouse, lines.Select(line => line.Product).ToArray(), lines.Select(line => line.Quantity).ToArray());
        await using var rows = await lookup.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            if (!rows.GetBoolean(0) || rows.IsDBNull(2))
            {
                throw Failure(StatusCode.NotFound, "The warehouse or a product in the document does not exist.");
            }

            if (rows.GetInt64(4) % QuantityStep(rows.GetInt32(3)) != 0)
            {
                throw Failure(StatusCode.InvalidArgument,
                    $"The quantity does not match the measurement unit of product {rows.GetGuid(1)}.");
            }
        }
    }

    private static async Task CheckReversalAsync(NpgsqlTransaction transaction, Guid original, CancellationToken token)
    {
        await using var lookup = Command(transaction, """
            SELECT kind, EXISTS (SELECT 1 FROM inventory_document WHERE reverses = $1),
                EXISTS (
                    SELECT 1 FROM inventory_document AS returned WHERE returned.return_of = $1
                    AND NOT EXISTS (SELECT 1 FROM inventory_document WHERE reverses = returned.id)
                )
            FROM inventory_document WHERE id = $1;
            """, original);
        await using var row = await lookup.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
        {
            throw Failure(StatusCode.NotFound, "The original document does not exist.");
        }

        if (row.GetString(0) == "reversal" || row.GetBoolean(1))
        {
            throw Failure(StatusCode.FailedPrecondition, "The document cannot be reversed.");
        }

        if (row.GetBoolean(2))
        {
            throw Failure(StatusCode.FailedPrecondition, "Reverse active returns before reversing the original document.");
        }
    }

    private static async Task<List<LotBalance>> ReadLotsAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, Guid warehouse, Guid product, CancellationToken token)
    {
        await using var query = new NpgsqlCommand("""
            SELECT lot.id, lot.receipt_id, lot.unit_cost_kopecks, lot.expiration_date, sum(m.quantity_milli)::bigint,
                COALESCE(lot.transferred_from_lot_id, 0), origin.kind = 'receipt',
                lot.egais_registration_id, lot.egais_form2_id, lot.egais_alcohol_code, lot.egais_waybill_line,
                COALESCE(traced.production_batch_number, ''), traced.lot_id IS NOT NULL
            FROM inventory_lot AS lot JOIN inventory_movement AS m ON m.lot_id = lot.id
            JOIN inventory_document AS origin ON origin.id = lot.receipt_id
            LEFT JOIN inventory_marking_receipt_lot AS traced ON traced.lot_id = lot.id
            WHERE lot.warehouse_id = $1 AND lot.product_id = $2
            GROUP BY lot.id, origin.id, traced.lot_id
            HAVING sum(m.quantity_milli) > 0
            ORDER BY lot.id;
            """, connection, transaction);
        query.Parameters.Add(new NpgsqlParameter { Value = warehouse });
        query.Parameters.Add(new NpgsqlParameter { Value = product });

        var result = new List<LotBalance>();
        await using var rows = await query.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            DateOnly? expiration = rows.IsDBNull(3) ? null : rows.GetFieldValue<DateOnly>(3);
            result.Add(new LotBalance(rows.GetInt64(0), rows.GetGuid(1), rows.GetInt64(2), expiration, rows.GetInt64(4),
                rows.GetInt64(5), rows.GetBoolean(6), rows.IsDBNull(7) ? null
                    : new EgaisLotReference(rows.GetString(7), rows.GetString(8), rows.GetString(9), rows.GetString(10)), rows.GetString(11), rows.GetBoolean(12)));
        }

        return result;
    }

    internal static async Task AddMovementAsync(NpgsqlTransaction transaction, Guid document, long lot, long quantity,
        CancellationToken token, bool identifiedEgaisSale = false, bool identifiedMarking = false)
    {
        await using var insert = Command(transaction, """
            INSERT INTO inventory_movement (document_id, lot_id, quantity_milli)
            SELECT $1, $2, $3
            WHERE ($5 OR NOT EXISTS (SELECT 1 FROM inventory_marking_receipt_lot WHERE lot_id = $2))
                AND ($3 >= 0 OR (($4 OR NOT EXISTS (
                SELECT 1 FROM inventory_lot lot
                JOIN inventory_egais_mark mark ON mark.receipt_id = lot.receipt_id AND mark.waybill_line = lot.egais_waybill_line
                JOIN inventory_egais_reserved_mark claim ON claim.code = mark.code
                JOIN inventory_egais_sale_reservation reservation ON reservation.reservation_id = claim.reservation_id
                WHERE lot.id = $2 AND reservation.expires_at > statement_timestamp()
            )) AND NOT EXISTS (
                SELECT 1 FROM (
                    SELECT quantity_milli FROM inventory_egais_write_off_claim WHERE lot_id = $2
                    UNION ALL SELECT quantity_milli FROM inventory_marked_sale_lot WHERE lot_id = $2
                    UNION ALL SELECT quantity_milli FROM inventory_marking_write_off_lot WHERE lot_id = $2
                ) AS held HAVING sum(held.quantity_milli) >
                    (SELECT sum(quantity_milli) FROM inventory_movement WHERE lot_id = $2) + $3
            )));
            """, document, lot, quantity, identifiedEgaisSale, identifiedMarking);
        if (await insert.ExecuteNonQueryAsync(token) == 0)
        {
            throw Failure(StatusCode.FailedPrecondition, "The movement would spend reserved stock.");
        }
    }

    private static async Task<long> CreateLotAsync(NpgsqlTransaction transaction, Guid origin, Guid warehouse, Guid product,
        long cost, DateOnly? expiration, CancellationToken token, EgaisLotReference? reference = null)
    {
        await using var insert = Command(transaction, """
            INSERT INTO inventory_lot (receipt_id, warehouse_id, product_id, unit_cost_kopecks, expiration_date,
                egais_registration_id, egais_form2_id, egais_alcohol_code, egais_waybill_line)
            VALUES ($1, $2, $3, $4, NULLIF($5, '')::date, NULLIF($6, ''), NULLIF($7, ''), NULLIF($8, ''), NULLIF($9, ''))
            RETURNING id;
            """, origin, warehouse, product, cost, FormatDate(expiration), reference?.RegistrationId ?? "",
            reference?.Form2 ?? "", reference?.AlcoholCode ?? "", reference?.WaybillLine ?? "");
        return (long)(await insert.ExecuteScalarAsync(token))!;
    }

    internal async Task<T> WriteAsync<T>(Func<NpgsqlTransaction, Task<T>> write, CancellationToken token)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var gate = Command(transaction, LockWrites);
        await gate.ExecuteNonQueryAsync(token);
        var result = await write(transaction);
        await transaction.CommitAsync(token);
        return result;
    }

    internal static NpgsqlCommand Command(NpgsqlTransaction transaction, string sql, params object[] values)
    {
        var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return command;
    }

    private static string FormatDate(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";

    private static RpcException Failure(StatusCode code, string message) => new(new Status(code, message));

    private sealed record LotBalance(long Id, Guid OriginId, long UnitCost, DateOnly? Expiration, long Quantity,
        long TransferredFrom, bool HasReceipt, EgaisLotReference? Egais, string ProductionBatchNumber, bool HasPackageTrace);
}

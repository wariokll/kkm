using Google.Protobuf;
using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;
using Retail.Marking;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeMarkedSalesAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 30;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var schema = Command(transaction, """
            CREATE TABLE inventory_marked_sale (
                receipt_id uuid PRIMARY KEY,
                cashier_id uuid NOT NULL,
                register_id uuid NOT NULL,
                request bytea NOT NULL,
                response bytea NOT NULL,
                fiscal_device_id uuid,
                fiscal_document_number bigint,
                UNIQUE (fiscal_device_id, fiscal_document_number)
            );
            CREATE TABLE inventory_marked_sale_code (
                identity text COLLATE "C" PRIMARY KEY,
                receipt_id uuid NOT NULL REFERENCES inventory_marked_sale(receipt_id)
            );
            CREATE TABLE inventory_marked_sale_lot (
                receipt_id uuid NOT NULL REFERENCES inventory_marked_sale(receipt_id),
                lot_id bigint NOT NULL REFERENCES inventory_lot(id),
                quantity_milli bigint NOT NULL CHECK (quantity_milli > 0),
                PRIMARY KEY (receipt_id, lot_id)
            );
            CREATE INDEX inventory_marked_sale_lot_claim ON inventory_marked_sale_lot(lot_id);
            INSERT INTO inventory_schema VALUES (30);
            """);
        await schema.ExecuteNonQueryAsync();
    }

    public async Task<PrepareMarkedSaleReply> PrepareMarkedSaleAsync(Guid actor, Guid receipt, Guid register,
        Guid warehouse, Guid epoch, SaleLineData[] lines, PrepareMarkedSaleRequest request,
        IRegisterMarkingCheck checker, CancellationToken token)
    {
        var body = request.ToByteArray();
        var identities = request.Marks.Select(mark => MarkingDataMatrix.Identity(mark.DataMatrix)).ToArray();
        var preliminary = await WriteAsync(async transaction =>
        {
            await RequireRegisterEpochAsync(transaction, epoch, token);
            await RequireMarkedSaleNotCancelledAsync(transaction, receipt, token);
            if (await ReadMarkedSaleAsync(transaction, actor, receipt, register, token) is { } existing)
            {
                return (Replay: ReplayMarkingPreparation(existing, body), Items: Array.Empty<RegisterMarkingItem>());
            }

            var items = await ValidateMarkingPreparationAsync(transaction, receipt, lines, request.Marks, identities, token);
            return (Replay: (PrepareMarkedSaleReply?)null, Items: items);
        }, token);
        if (preliminary.Replay is { } replay)
        {
            return replay;
        }

        var reply = await checker.CheckForCheckoutAsync(preliminary.Items, token);
        if (reply.RejectionReason.Length > 0)
        {
            return reply;
        }

        return await WriteAsync(async transaction =>
        {
            await RequireRegisterEpochAsync(transaction, epoch, token);
            await RequireMarkedSaleNotCancelledAsync(transaction, receipt, token);
            if (await ReadMarkedSaleAsync(transaction, actor, receipt, register, token) is { } existing)
            {
                return ReplayMarkingPreparation(existing, body);
            }

            var items = await ValidateMarkingPreparationAsync(transaction, receipt, lines, request.Marks, identities, token);
            if (reply.Marks.Count != items.Length || !items.Zip(reply.Marks).All(pair =>
                pair.First.Scan.Equals(pair.Second.Scan) && pair.First.ProductGroup == pair.Second.ProductGroup))
            {
                throw Failure(StatusCode.Aborted, "The product group changed during the marking check.");
            }

            await CheckRegisterSalePricingAsync(transaction, request.Sale.Pricing, lines, token);
            var allocations = await AllocateMarkedSaleAsync(transaction, warehouse, lines, request.Marks, identities, token);
            if (allocations is null)
            {
                return new PrepareMarkedSaleReply { RejectionReason = "expired" };
            }
            reply.AuthorizationId = Guid.CreateVersion7().ToString();
            await using var insert = Command(transaction, """
                INSERT INTO inventory_marked_sale(receipt_id, cashier_id, register_id, request, response)
                VALUES ($1, $2, $3, $4, $5);
                """, receipt, actor, register, body, reply.ToByteArray());
            await insert.ExecuteNonQueryAsync(token);
            await using var codes = Command(transaction, """
                INSERT INTO inventory_marked_sale_code(identity, receipt_id) SELECT unnest($2::text[]), $1;
                """, receipt, identities);
            await codes.ExecuteNonQueryAsync(token);
            await using var lots = Command(transaction, """
                INSERT INTO inventory_marked_sale_lot(receipt_id, lot_id, quantity_milli)
                SELECT $1, lot_id, quantity_milli FROM unnest($2::bigint[], $3::bigint[]) AS lot(lot_id, quantity_milli);
                """, receipt, allocations.Select(item => item.Lot).ToArray(), allocations.Select(item => item.Quantity).ToArray());
            await lots.ExecuteNonQueryAsync(token);
            await audit.AppendAsync(transaction, actor, "register.marked_sale_prepared", receipt, token);
            return reply;
        }, token);
    }

    private async Task<List<StockAllocation>?> AllocateMarkedSaleAsync(NpgsqlTransaction transaction, Guid warehouse,
        SaleLineData[] lines, IReadOnlyList<RegisterMarkingCode> scans, string[] identities, CancellationToken token)
    {
        var known = await ReadReceivedCodesAsync(transaction, identities, token);
        foreach (var scan in scans)
        {
            if (known.TryGetValue(MarkingDataMatrix.Identity(scan.DataMatrix), out var code)
                && (code.Warehouse != warehouse || code.Product != Guid.Parse(scan.ProductId)))
            {
                throw Failure(StatusCode.FailedPrecondition, "A received marking code belongs to a different warehouse or product.");
            }
        }
        // The acquired write lock and exact lot/date lookup both precede the clock
        // read. The recorded date itself is included.
        if (known.Count != 0 && markedSaleExpiry.Zone(warehouse) is { } zone
            && await EarliestRecordedExpiryAsync(transaction, known.Values.Select(code => code.Lot).Distinct().ToArray(), token)
                is { } recordedExpiry && recordedExpiry < markedSaleExpiry.LocalDate(zone))
        {
            return null;
        }

        var tracked = known.Values.GroupBy(code => (code.Product, code.Lot))
            .Select(group => new MovementLine(new SaleLineData(group.Key.Product, group.Count() * 1000L), group.Key.Lot)).ToArray();
        var trackedQuantity = tracked.ToLookup(line => line.Item.Product);
        var fifo = lines.Select(line => new SaleLineData(line.Product,
                line.Quantity - trackedQuantity[line.Product].Sum(known => known.Item.Quantity)))
            .Where(line => line.Quantity > 0).Select(line => new MovementLine(line, 0)).ToArray();
        var allocations = await AllocateStockAsync(transaction, warehouse, fifo, token);
        if (tracked.Length != 0)
        {
            allocations.AddRange(await AllocateStockAsync(transaction, warehouse, tracked, token, trackedMarkingLots: true));
        }
        return allocations;
    }

    private static async Task<DateOnly?> EarliestRecordedExpiryAsync(NpgsqlTransaction transaction, long[] lots,
        CancellationToken token)
    {
        // These are the exact accepted KM-to-lot IDs, not FIFO lots for the SKU.
        await using var query = Command(transaction, "SELECT min(expiration_date) FROM inventory_lot WHERE id = ANY($1);", lots);
        await using var rows = await query.ExecuteReaderAsync(token);
        await rows.ReadAsync(token);
        return rows.IsDBNull(0) ? null : rows.GetFieldValue<DateOnly>(0);
    }

    private static async Task<RegisterMarkingItem[]> ValidateMarkingPreparationAsync(NpgsqlTransaction transaction, Guid receipt,
        SaleLineData[] lines, IReadOnlyList<RegisterMarkingCode> scans, string[] identities, CancellationToken token)
    {
        await using var unavailable = Command(transaction, """
            SELECT EXISTS (SELECT 1 FROM inventory_document WHERE id = $1
                UNION ALL SELECT 1 FROM prototype_events WHERE event_id = $1
                UNION ALL SELECT 1 FROM inventory_marked_return WHERE receipt_id = $1
                UNION ALL SELECT 1 FROM inventory_marking_write_off WHERE id = $1
                UNION ALL SELECT 1 FROM inventory_egais_sale_reservation WHERE receipt_id = $1);
            """, receipt);
        if (await unavailable.ExecuteScalarAsync(token) is true)
        {
            throw Failure(StatusCode.AlreadyExists, "The receipt has already been used.");
        }
        await using var heldCode = Command(transaction, """
            SELECT 1 FROM inventory_marked_sale_code WHERE identity = ANY($1)
            UNION ALL SELECT 1 FROM inventory_marking_write_off_code WHERE identity = ANY($1) LIMIT 1;
            """, (object)identities);
        if (await heldCode.ExecuteScalarAsync(token) is not null)
        {
            throw Failure(StatusCode.FailedPrecondition, "A marking code is reserved or has already been sold.");
        }

        await using var query = Command(transaction, """
            SELECT p.id, p.marking_group_id, p.quantity_kind, (p.requires_egais_mark OR p.egais_alcohol OR p.alcohol_kind <> ''),
                ARRAY(SELECT barcode FROM inventory_product_barcode WHERE product_id = p.id)
            FROM inventory_product AS p WHERE p.id = ANY($1);
            """, lines.Select(line => line.Product).ToArray());
        var products = new Dictionary<Guid, (int Group, ProductQuantityKind Kind, bool Alcohol, string[] Barcodes)>();
        await using (var rows = await query.ExecuteReaderAsync(token))
        {
            while (await rows.ReadAsync(token))
            {
                products.Add(rows.GetGuid(0), (rows.GetInt32(1), (ProductQuantityKind)rows.GetInt32(2),
                    rows.GetBoolean(3), rows.GetFieldValue<string[]>(4)));
            }
        }

        if (products.Count != lines.Length || products.Values.Any(product => product.Alcohol))
        {
            throw Failure(StatusCode.FailedPrecondition, "Provide valid products for a marked sale without EGAIS alcohol.");
        }

        var scansByProduct = scans.ToLookup(scan => Guid.Parse(scan.ProductId));
        if (scansByProduct.Any(group => !products.ContainsKey(group.Key)))
        {
            throw Failure(StatusCode.InvalidArgument, "Every mark must belong to a sale line.");
        }
        foreach (var line in lines)
        {
            var product = products[line.Product];
            var count = scansByProduct[line.Product].Count();
            if (product.Group == 0 ? count != 0 : product.Kind != ProductQuantityKind.Piece || line.Quantity != count * 1000L)
            {
                throw Failure(StatusCode.FailedPrecondition, "Supply one marking code for each marked package.");
            }
        }

        return scans.Select(scan =>
        {
            var product = products[Guid.Parse(scan.ProductId)];
            if (!MarkingDataMatrix.TryGetGtin(scan.DataMatrix, out var gtin)
                || !product.Barcodes.Any(barcode => MarkingDataMatrix.MatchesGtin(barcode, gtin)))
            {
                throw Failure(StatusCode.InvalidArgument, "The marking GTIN does not match the product.");
            }
            return new RegisterMarkingItem(scan, product.Group);
        }).ToArray();
    }

    private static async Task ApplyMarkedSaleAsync(NpgsqlTransaction transaction, Guid actor, Guid receipt, Guid register,
        RegisterMarkedFiscalConfirmation confirmation, byte[] request, CancellationToken token)
    {
        var stored = await ReadMarkedSaleAsync(transaction, actor, receipt, register, token)
            ?? throw Failure(StatusCode.FailedPrecondition, "The marked sale has no authorization.");
        var prepared = PrepareMarkedSaleRequest.Parser.ParseFrom(stored.Request);
        var authorized = PrepareMarkedSaleReply.Parser.ParseFrom(stored.Response);
        var expectedSale = SubmitRegisterSaleRequest.Parser.ParseFrom(request);
        expectedSale.MarkingConfirmation = null;
        if (!prepared.Sale.Equals(expectedSale) || confirmation.AuthorizationId != authorized.AuthorizationId
            || !confirmation.Marks.SequenceEqual(authorized.Marks) || confirmation.FiscalDeviceId != prepared.FiscalDeviceId
            || confirmation.FiscalShiftId != prepared.FiscalShiftId
            || confirmation.ConfirmedAtUnixMilliseconds / 1000 < authorized.Marks.Max(mark => mark.RequestTimestampMilliseconds) / 1000)
        {
            throw Failure(StatusCode.FailedPrecondition, "The marked fiscal receipt does not match its authorization.");
        }
        await RequireUnusedMarkingDocumentAsync(transaction, Guid.Parse(confirmation.FiscalDeviceId), confirmation.FiscalDocumentNumber, token);

        await using var release = Command(transaction, """
            DELETE FROM inventory_marked_sale_lot WHERE receipt_id = $1 RETURNING lot_id, quantity_milli;
            """, receipt);
        var allocations = new List<StockAllocation>();
        await using (var rows = await release.ExecuteReaderAsync(token))
        {
            while (await rows.ReadAsync(token))
            {
                allocations.Add(new StockAllocation(rows.GetInt64(0), rows.GetInt64(1)));
            }
        }
        if (allocations.Count == 0)
        {
            throw Failure(StatusCode.FailedPrecondition, "The marked sale no longer holds stock.");
        }

        foreach (var allocation in allocations)
        {
            await AddMovementAsync(transaction, receipt, allocation.Lot, -allocation.Quantity, token, identifiedMarking: true);
        }
        await using var posted = Command(transaction, """
            UPDATE inventory_marked_sale SET fiscal_device_id = $2, fiscal_document_number = $3 WHERE receipt_id = $1;
            """, receipt, Guid.Parse(confirmation.FiscalDeviceId), confirmation.FiscalDocumentNumber);
        await posted.ExecuteNonQueryAsync(token);
    }

    private static PrepareMarkedSaleReply ReplayMarkingPreparation(MarkedSale stored, byte[] body)
    {
        if (!stored.Request.AsSpan().SequenceEqual(body))
        {
            throw Failure(StatusCode.AlreadyExists, "The marked sale has a different authorization request.");
        }
        return PrepareMarkedSaleReply.Parser.ParseFrom(stored.Response);
    }

    private static async Task<MarkedSale?> ReadMarkedSaleAsync(NpgsqlTransaction transaction, Guid actor, Guid receipt,
        Guid register, CancellationToken token)
    {
        await using var lookup = Command(transaction, """
            SELECT cashier_id, register_id, request, response FROM inventory_marked_sale WHERE receipt_id = $1;
            """, receipt);
        await using var rows = await lookup.ExecuteReaderAsync(token);
        if (!await rows.ReadAsync(token))
        {
            return null;
        }
        if (rows.GetGuid(0) != actor || rows.GetGuid(1) != register)
        {
            throw Failure(StatusCode.PermissionDenied, "The marked sale belongs to another register or cashier.");
        }

        return new MarkedSale(rows.GetFieldValue<byte[]>(2), rows.GetFieldValue<byte[]>(3));
    }

    private static async Task RequireUnmarkedReturnAsync(NpgsqlTransaction transaction, Guid receipt, CancellationToken token)
    {
        await using var lookup = Command(transaction, """
            SELECT 1 FROM inventory_marked_sale WHERE receipt_id = $1 AND fiscal_document_number IS NOT NULL
            UNION ALL SELECT 1 FROM inventory_marked_return WHERE receipt_id = $1 AND fiscal_document_number IS NOT NULL;
            """, receipt);
        if (await lookup.ExecuteScalarAsync(token) is not null)
        {
            throw Failure(StatusCode.FailedPrecondition, "A marked sale requires a marked return.");
        }
    }

    private sealed record MarkedSale(byte[] Request, byte[] Response);
}

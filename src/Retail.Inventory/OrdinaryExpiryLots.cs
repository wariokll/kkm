using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Npgsql;
using NpgsqlTypes;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed partial class StockService
{
    [Authorize(Roles = ReadRoles)]
    public override Task<ListOrdinaryExpiryLotsReply> ListOrdinaryExpiryLots(
        ListOrdinaryExpiryLotsRequest request, ServerCallContext context)
    {
        if (request.InteractionMode != LotExpiryInteractionMode.ManualSelection)
        {
            throw Invalid("Choose manual lot selection explicitly.");
        }
        if (request.PageSize is < 0 or > 100 || request.AfterLotId < 0)
        {
            throw Invalid("Invalid size or cursor for ordinary lot listing.");
        }

        return inventory.ListOrdinaryExpiryLotsAsync(RequiredId(request.WarehouseId, "warehouse_id"),
            RequiredId(request.ProductId, "product_id"), Date(request.OperationalDate, "operational_date"),
            request.AfterLotId, request.PageSize == 0 ? 50 : request.PageSize, context.CancellationToken);
    }

    [Authorize(Roles = WriteRoles)]
    public override Task<GetOrdinaryExpiryLotForLabelReply> GetOrdinaryExpiryLotForLabel(
        GetOrdinaryExpiryLotForLabelRequest request, ServerCallContext context)
    {
        if (request.LotId <= 0) throw Invalid("Choose a positive lot ID from the selected warehouse and product.");
        return inventory.GetOrdinaryExpiryLotForLabelAsync(RequiredId(request.WarehouseId, "warehouse_id"),
            RequiredId(request.ProductId, "product_id"), Date(request.OperationalDate, "operational_date"),
            request.LotId, context.CancellationToken);
    }

    [Authorize(Roles = ReadRoles)]
    public override Task<ResolveOrdinaryExpiryLotReply> ResolveOrdinaryExpiryLot(
        ResolveOrdinaryExpiryLotRequest request, ServerCallContext context)
    {
        if (request.InteractionMode != LotExpiryInteractionMode.InternalLotCode)
        {
            throw Invalid("Choose an internal lot code explicitly; a product barcode is not a lot code.");
        }
        if (!OrdinaryExpiryLotCode.TryParse(request.LotCode, out var code))
        {
            throw Invalid("Provide the complete canonical internal LOT1 code, not a UPC/EAN, raw lot ID or marking code.");
        }

        return inventory.ResolveOrdinaryExpiryLotAsync(RequiredId(request.WarehouseId, "warehouse_id"),
            RequiredId(request.ProductId, "product_id"), Date(request.OperationalDate, "operational_date"),
            code, context.CancellationToken);
    }
}

internal readonly record struct OrdinaryExpiryLotCode(Guid Stamp, long LotId)
{
    internal string Format() => "LOT1:" + Stamp.ToString("N") + ":" + LotId.ToString(CultureInfo.InvariantCulture);

    internal static OrdinaryExpiryLotCode Create(Guid epoch, Guid birthDocument, long lotId)
    {
        Span<byte> identity = stackalloc byte[44];
        "LOT1"u8.CopyTo(identity);
        epoch.TryWriteBytes(identity[4..20], bigEndian: true, out _);
        birthDocument.TryWriteBytes(identity[20..36], bigEndian: true, out _);
        BinaryPrimitives.WriteInt64BigEndian(identity[36..],lotId);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(identity,digest);
        return new(new Guid(digest[..16],bigEndian:true),lotId);
    }

    internal static bool TryParse(string code, out OrdinaryExpiryLotCode result)
    {
        result = default;
        if (code.Length is < 39 or > 57 || !code.StartsWith("LOT1:", StringComparison.Ordinal) || code[37] != ':'
            || !Guid.TryParseExact(code.AsSpan(5,32), "N", out var stamp) || stamp == Guid.Empty
            || !long.TryParse(code.AsSpan(38), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
        {
            return false;
        }
        var parsed = new OrdinaryExpiryLotCode(stamp,id);
        if (!string.Equals(code,parsed.Format(),StringComparison.Ordinal))
        {
            return false;
        }
        result = parsed;
        return true;
    }
}

internal sealed partial class PostgresInventory
{
    private const string OrdinaryLotBirthSql = """
        CASE WHEN lot.transferred_from_lot_id IS NULL THEN lot.receipt_id ELSE (
            SELECT CASE WHEN count(*) = 1 THEN min(m.document_id::text)::uuid END
            FROM inventory_movement AS m JOIN inventory_document AS d ON d.id = m.document_id
            WHERE m.lot_id = lot.id AND m.quantity_milli > 0 AND d.kind = 'transfer'
        ) END
        """;

    public async Task<ListOrdinaryExpiryLotsReply> ListOrdinaryExpiryLotsAsync(Guid warehouse, Guid product,
        DateOnly operationalDate, long after, int pageSize, CancellationToken token)
    {
        var rows = await ReadOrdinaryExpiryLotsAsync(warehouse,product,operationalDate,after,pageSize+1,null,null,token);
        var page = new ListOrdinaryExpiryLotsReply
        {
            OperationalDate = FormatDate(operationalDate), NextAfterLotId = after, HasMore = rows.Count > pageSize
        };
        page.Lots.AddRange(rows.Take(pageSize));
        if (page.Lots.Count > 0) page.NextAfterLotId = page.Lots[^1].LotId;
        return page;
    }

    public async Task<ResolveOrdinaryExpiryLotReply> ResolveOrdinaryExpiryLotAsync(Guid warehouse, Guid product,
        DateOnly operationalDate, OrdinaryExpiryLotCode code, CancellationToken token)
    {
        var rows = await ReadOrdinaryExpiryLotsAsync(warehouse,product,operationalDate,0,1,code.LotId,code,token);
        if (rows.Count == 0)
        {
            throw Failure(StatusCode.NotFound, "No free ordinary lot matches this code, warehouse and product.");
        }
        return new ResolveOrdinaryExpiryLotReply { OperationalDate = FormatDate(operationalDate), Lot = rows.Single() };
    }

    public async Task<GetOrdinaryExpiryLotForLabelReply> GetOrdinaryExpiryLotForLabelAsync(Guid warehouse,
        Guid product, DateOnly operationalDate, long lot, CancellationToken token)
    {
        var rows = await ReadOrdinaryExpiryLotsAsync(warehouse,product,operationalDate,0,1,lot,null,token);
        if (rows.Count == 0) throw Failure(StatusCode.NotFound, "No free ordinary lot matches the warehouse, product and lot ID.");
        return new GetOrdinaryExpiryLotForLabelReply
        {
            WarehouseId = warehouse.ToString(), ProductId = product.ToString(),
            OperationalDate = FormatDate(operationalDate), Lot = rows.Single()
        };
    }

    private async Task<List<OrdinaryExpiryLot>> ReadOrdinaryExpiryLotsAsync(Guid warehouse, Guid product,
        DateOnly operationalDate, long after, int limit, long? exactId, OrdinaryExpiryLotCode? code, CancellationToken token)
    {
        // Both discovery and exact resolution use the same read snapshot, ordinary-lot restrictions
        // and existing hold accounting. Neither operation creates a reservation or pins a checkout lot.
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var query = new NpgsqlCommand($$"""
            WITH scope AS (
                SELECT (
                    SELECT epoch FROM inventory_stock_epoch
                ) AS epoch,
                EXISTS (SELECT 1 FROM inventory_warehouse WHERE id = $1) AS warehouse_found,
                p.id IS NOT NULL AS product_found,
                p.id IS NOT NULL AND NOT p.requires_marking AND p.marking_group_id = 0
                    AND NOT p.requires_egais_mark AND NOT p.egais_alcohol AND p.alcohol_kind = '' AS ordinary_product
                FROM (VALUES (1)) AS one(dummy) LEFT JOIN inventory_product AS p ON p.id = $2
            )
            SELECT scope.epoch, scope.warehouse_found, scope.product_found, scope.ordinary_product,
                free_lot.id, free_lot.expiration_date, free_lot.free_quantity::bigint, free_lot.birth_document
            FROM scope
            LEFT JOIN LATERAL (
                SELECT lot.id, lot.expiration_date, balance.free_quantity, birth.document_id AS birth_document
                FROM inventory_lot AS lot
                CROSS JOIN LATERAL (SELECT {{ExpiryFreeQuantitySql}} AS free_quantity) AS balance
                CROSS JOIN LATERAL (
                    SELECT {{OrdinaryLotBirthSql}} AS document_id
                ) AS birth
                WHERE scope.warehouse_found AND scope.ordinary_product
                    AND lot.warehouse_id = $1 AND lot.product_id = $2 AND lot.id > $3
                    AND ($4 IS NULL OR lot.id = $4)
                    AND birth.document_id IS NOT NULL
                    AND lot.egais_registration_id IS NULL
                    AND NOT EXISTS (SELECT 1 FROM inventory_marking_receipt_lot AS traced WHERE traced.lot_id = lot.id)
                    AND NOT ({{ExpiryEgaisSourceHoldSql}})
                    AND balance.free_quantity > 0
                ORDER BY lot.id
                LIMIT $5
            ) AS free_lot ON TRUE
            ORDER BY free_lot.id;
            """,connection);
        query.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = warehouse });
        query.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = product });
        query.Parameters.Add(new NpgsqlParameter<long> { TypedValue = after });
        query.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bigint, Value = (object?)exactId ?? DBNull.Value });
        query.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit });

        var result = new List<OrdinaryExpiryLot>();
        await using var rows = await query.ExecuteReaderAsync(token);
        if (!await rows.ReadAsync(token))
        {
            throw Failure(StatusCode.Internal, "The stock scope could not be read.");
        }
        var epoch = rows.GetGuid(0);
        if (!rows.GetBoolean(1) || !rows.GetBoolean(2))
        {
            throw Failure(StatusCode.NotFound, "The warehouse or product does not exist.");
        }
        if (!rows.GetBoolean(3))
        {
            throw Failure(StatusCode.FailedPrecondition, "This product requires a separate regulated or marked workflow.");
        }

        do
        {
            if (rows.IsDBNull(4)) continue;
            var id = rows.GetInt64(4);
            var label = OrdinaryExpiryLotCode.Create(epoch,rows.GetGuid(7),id);
            if (code is { } requested && label != requested) continue;
            var expiry = rows.IsDBNull(5) ? (DateOnly?)null : rows.GetFieldValue<DateOnly>(5);
            result.Add(new OrdinaryExpiryLot
            {
                LotId = id,
                LotCode = label.Format(),
                FreeQuantityMilli = rows.GetInt64(6),
                ExpirationDate = FormatDate(expiry),
                Status = expiry is null ? StockLotExpiryStatus.Undated
                    : expiry < operationalDate ? StockLotExpiryStatus.Expired : StockLotExpiryStatus.DatedNotExpired
            });
        } while (await rows.ReadAsync(token));
        return result;
    }
}

using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Grpc.Core;
using Npgsql;
using Retail.ExactLot.Fixture.V1;
using Retail.Inventory;
using static Retail.Inventory.PostgresInventory;

internal sealed partial class ExactLotService
{
    private const string OrdinaryFixtureLotSql = """
        p.source_system = 'exact-fixture' AND NOT p.requires_egais_mark AND NOT p.requires_marking
        AND p.marking_group_id = 0 AND p.alcohol_kind = '' AND l.egais_registration_id IS NULL
        AND NOT EXISTS (SELECT 1 FROM inventory_marking_receipt_lot WHERE lot_id = l.id)
        """;

    public override Task<PreviewLotsReply> ListPreviewLots(PreviewLotsRequest request, ServerCallContext call)
    {
        Authenticate(call);
        RequirePreviewScope(request.WarehouseId, request.RegisterId, request.ProductId);
        return ReadPreviewLotsAsync(null, call.CancellationToken);
    }

    public override async Task<PreviewLot> ResolvePreviewLot(ResolvePreviewLotRequest request, ServerCallContext call)
    {
        Authenticate(call);
        RequirePreviewScope(request.WarehouseId, request.RegisterId, request.ProductId);
        if (!OrdinaryExpiryLotCode.TryParse(request.Code, out var code))
            throw Fail(StatusCode.InvalidArgument, "Enter a complete canonical fixture LOT1 code.");
        var preview = await ReadPreviewLotsAsync(code.LotId, call.CancellationToken);
        var match = preview.Lots.SingleOrDefault();
        if (match is null || !string.Equals(match.Code, request.Code, StringComparison.Ordinal))
            throw Fail(StatusCode.NotFound, "No ordinary fixture lot matches this code in the enrolled pool.");
        return match;
    }

    private static void RequirePreviewScope(string warehouse, string register, string product)
    {
        if (Id(warehouse) != FixtureData.Warehouse || Id(register) != FixtureData.Register || Id(product) != FixtureData.Product)
            throw Fail(StatusCode.PermissionDenied, "The terminal, warehouse and product are outside the fixture scope.");
    }

    private async Task<PreviewLotsReply> ReadPreviewLotsAsync(long? lotId, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await using (var readOnly = Command(transaction, "SET TRANSACTION READ ONLY;"))
            await readOnly.ExecuteNonQueryAsync(token);
        var date = settings.Today;
        await using var query = Command(transaction, $"""
            SELECT l.id, l.expiration_date, greatest(0,
                COALESCE((SELECT sum(quantity_milli) FROM inventory_movement WHERE lot_id = l.id), 0)
                - COALESCE((SELECT sum(qty) FROM exact_fixture_hold WHERE lot_id = l.id), 0)
                - COALESCE((SELECT sum(quantity_milli) FROM inventory_egais_write_off_claim WHERE lot_id = l.id), 0)
                - COALESCE((SELECT sum(quantity_milli) FROM inventory_marked_sale_lot WHERE lot_id = l.id), 0)
                - COALESCE((SELECT sum(quantity_milli) FROM inventory_marking_write_off_lot WHERE lot_id = l.id), 0)
                )::bigint, l.receipt_id
            FROM inventory_lot AS l JOIN inventory_product AS p ON p.id = l.product_id
            WHERE l.warehouse_id = $1 AND l.product_id = $2 AND ($3 = 0 OR l.id = $3)
                AND {OrdinaryFixtureLotSql}
            ORDER BY l.id;
            """, FixtureData.Warehouse, FixtureData.Product, lotId ?? 0L);
        var reply = new PreviewLotsReply { WarehouseLocalDate = PreviewDate(date) };
        await using (var rows = await query.ExecuteReaderAsync(token))
        {
            while (await rows.ReadAsync(token))
            {
                var id = rows.GetInt64(0);
                var expiration = rows.IsDBNull(1) ? (DateOnly?)null : rows.GetFieldValue<DateOnly>(1);
                reply.Lots.Add(new PreviewLot
                {
                    LotId = id,
                    Code = PreviewCode(id, rows.GetGuid(3)),
                    ExpirationDate = expiration is { } expiry ? PreviewDate(expiry) : "",
                    FreeQuantityMilli = rows.GetInt64(2),
                    Expired = expiration is { } until && until < date,
                    WarehouseLocalDate = reply.WarehouseLocalDate
                });
            }
        }
        var standard = await ReadStandardPriceAsync(transaction, FixtureData.Product, date, token);
        if (standard is not null)
        {
            foreach (var lot in reply.Lots)
            {
                lot.StandardUnitAmountKopecks = standard.Amount;
                lot.StandardPriceId = standard.Id.ToString();
                lot.StandardVatRateId = standard.VatRateId.ToString();
                if (!lot.Expired && await ReadActiveMarkdownAsync(transaction, lot.LotId, FixtureData.Product,
                    date, standard, token) is { } markdown)
                {
                    lot.MarkdownId = markdown.Id.ToString();
                    lot.MarkdownUnitAmountKopecks = markdown.Amount;
                }
            }
        }
        return reply;
    }

    private string PreviewCode(long lotId, Guid receipt)
    {
        var database = new NpgsqlConnectionStringBuilder(settings.Database).Database;
        var scope = FormattableString.Invariant(
            $"fixture-lot-v1:{database}:{Warehouse}:{FixtureData.Product:D}:{receipt:D}:{lotId}");
        var digest = HMACSHA256.HashData(Convert.FromHexString(settings.Token), Encoding.ASCII.GetBytes(scope));
        return new OrdinaryExpiryLotCode(new Guid(digest.AsSpan(0, 16), bigEndian: true), lotId).Format();
    }

    private static string PreviewDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

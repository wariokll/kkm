using Grpc.Core;
using Npgsql;

namespace Retail.Inventory;

public sealed record MarkingProduct(int GroupId, IReadOnlyList<string> Barcodes);

public interface IInventoryMarkingCatalog
{
    Task<IReadOnlyDictionary<Guid, MarkingProduct>> ReadMarkingProductsAsync(Guid[] productIds, CancellationToken token);
}

internal sealed partial class PostgresInventory : IInventoryMarkingCatalog
{
    private static async Task InitializeMarkingCatalogAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 29;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var migration = Command(transaction, """
            ALTER TABLE inventory_product ADD COLUMN marking_group_id integer NOT NULL DEFAULT 0 CHECK (marking_group_id >= 0);
            INSERT INTO inventory_schema VALUES (29);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyDictionary<Guid, MarkingProduct>> ReadMarkingProductsAsync(Guid[] productIds, CancellationToken token)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var query = new NpgsqlCommand("""
            SELECT p.id, p.marking_group_id, ARRAY(SELECT barcode FROM inventory_product_barcode WHERE product_id = p.id)
            FROM inventory_product AS p WHERE p.id = ANY($1);
            """, connection);
        query.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = productIds });
        await using var rows = await query.ExecuteReaderAsync(token);
        var result = new Dictionary<Guid, MarkingProduct>();
        while (await rows.ReadAsync(token))
        {
            result.Add(rows.GetGuid(0), new MarkingProduct(rows.GetInt32(1), rows.GetFieldValue<string[]>(2)));
        }

        return result;
    }

    private static async Task RequireSaleWithoutPiotMarksAsync(NpgsqlTransaction transaction, SaleLineData[] lines,
        CancellationToken token)
    {
        await using var query = Command(transaction, """
            SELECT 1 FROM inventory_product WHERE id = ANY($1) AND marking_group_id > 0 LIMIT 1;
            """, lines.Select(line => line.Product).ToArray());
        if (await query.ExecuteScalarAsync(token) is not null)
        {
            throw Failure(StatusCode.FailedPrecondition, "Product requires a TS Piot check before sale.");
        }
    }
}

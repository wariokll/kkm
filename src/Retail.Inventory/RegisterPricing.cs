using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;
using Retail.Pricing;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializePriceDiscountsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 14;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var migration = Command(transaction, """
            ALTER TABLE inventory_product_price ADD COLUMN discount_basis_points integer NOT NULL DEFAULT 0
                CHECK (discount_basis_points BETWEEN 0 AND 10000);
            INSERT INTO inventory_schema VALUES (14);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    private static async Task CheckRegisterSalePricingAsync(NpgsqlTransaction transaction, RegisterSalePricing pricing,
        SaleLineData[] lines, CancellationToken token)
    {
        if (pricing.Lines.Count != lines.Length)
        {
            throw Invalid("Supply pricing for every receipt line.");
        }

        var priceType = RequiredId(pricing.PriceTypeId, "price_type_id");
        var quantities = lines.ToDictionary(line => line.Product, line => line.Quantity);
        var byProduct = new Dictionary<Guid, RegisterSaleLinePricing>();
        var priceIds = new Guid[lines.Length];
        var rates = new int[lines.Length];
        for (var index = 0; index < lines.Length; index++)
        {
            var detail = pricing.Lines[index];
            var product = RequiredId(detail.ProductId, "pricing.product_id");
            if (!quantities.ContainsKey(product) || !byProduct.TryAdd(product, detail) || detail.VatRateBasisPoints is < 0 or > 10000
                || detail.TotalKopecks < 0 || detail.VatKopecks < 0 || detail.DiscountKopecks < 0 || detail.VatKopecks > detail.TotalKopecks)
            {
                throw Invalid("Receipt pricing must match the receipt products and contain valid amounts.");
            }

            priceIds[index] = RequiredId(detail.PriceId, "pricing.price_id");
            rates[index] = detail.VatRateBasisPoints;
        }

        await using var query = Command(transaction, """
            SELECT p.id, p.product_id, p.amount_kopecks, p.includes_vat, p.discount_basis_points, quoted.rate
            FROM unnest($1::uuid[], $2::integer[]) quoted(price_id, rate)
            JOIN inventory_product_price p ON p.id = quoted.price_id
            WHERE p.price_type_id = $3 AND EXISTS (
                SELECT 1 FROM inventory_vat_rate v WHERE v.code = p.vat_code AND v.rate_basis_points = quoted.rate
            );
            """, priceIds, rates, priceType);
        await using var rows = await query.ExecuteReaderAsync(token);
        decimal subtotal = 0;
        while (await rows.ReadAsync(token))
        {
            var product = rows.GetGuid(1);
            if (!byProduct.Remove(product, out var detail) || !Guid.Parse(detail.PriceId).Equals(rows.GetGuid(0))
                || rows.GetInt32(5) != detail.VatRateBasisPoints)
            {
                throw Failure(StatusCode.FailedPrecondition, "The quoted price does not match the receipt product.");
            }

            var (total, vat, discount) = RegisterLinePricing.Calculate(rows.GetInt64(2), quantities[product], rows.GetBoolean(3),
                detail.VatRateBasisPoints, rows.GetInt32(4));
            if (total != detail.TotalKopecks || vat != detail.VatKopecks || discount != detail.DiscountKopecks)
            {
                throw Failure(StatusCode.FailedPrecondition, "The receipt amounts do not match the quoted price and discount.");
            }

            subtotal += total + discount;
        }

        if (byProduct.Count != 0 || subtotal > long.MaxValue)
        {
            throw Failure(StatusCode.FailedPrecondition, "A quoted price or VAT rate is unavailable, or the subtotal is too large.");
        }
    }
}

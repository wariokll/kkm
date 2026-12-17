using System.Globalization;
using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private const string EffectivePriceSql = """
        SELECT candidate.* FROM inventory_product_price AS candidate
        WHERE candidate.product_id = $1 AND candidate.price_type_id = $2 AND candidate.effective_from <= $3
            AND NOT EXISTS (SELECT 1 FROM inventory_document WHERE reverses = candidate.revaluation_id)
        ORDER BY candidate.effective_from DESC, candidate.publication_order DESC LIMIT 1
        """;

    private const string DocumentColumns = "d.id, d.kind, d.posted_at, d.reverses, reversal.id, d.return_of";

    private static async Task InitializeRevaluationsAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 9;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var migration = Command(transaction, """
            ALTER TABLE inventory_document
                DROP CONSTRAINT inventory_document_kind_check,
                ADD CONSTRAINT inventory_document_kind_check CHECK (kind IN
                    ('receipt', 'sale', 'reversal', 'customer_return', 'supplier_return',
                     'write_off', 'transfer', 'inventory_count', 'revaluation'));
            ALTER TABLE inventory_product_price
                DROP CONSTRAINT inventory_product_price_product_id_price_type_id_effective__key,
                ADD COLUMN publication_order bigint GENERATED ALWAYS AS IDENTITY,
                ADD COLUMN revaluation_id uuid REFERENCES inventory_document (id),
                ADD COLUMN previous_price_id uuid REFERENCES inventory_product_price (id),
                ADD CHECK ((revaluation_id IS NULL) = (previous_price_id IS NULL));
            CREATE UNIQUE INDEX inventory_product_price_direct_date
                ON inventory_product_price (product_id, price_type_id, effective_from) WHERE revaluation_id IS NULL;
            CREATE INDEX inventory_product_price_lookup
                ON inventory_product_price (product_id, price_type_id, effective_from DESC, publication_order DESC);
            CREATE UNIQUE INDEX inventory_product_price_revaluation_product
                ON inventory_product_price (revaluation_id, product_id) WHERE revaluation_id IS NOT NULL;
            INSERT INTO inventory_schema VALUES (9);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    public Task<DocumentReply> PostRevaluationAsync(Guid actor, Guid id, Guid priceType, DateOnly effectiveFrom,
        RevaluationPriceChange[] lines, byte[] request, CancellationToken token) =>
        PostAsync(actor, id, "revaluation", request, null, null, async transaction =>
        {
            await CheckReferenceExistsAsync(transaction, "inventory_price_type", priceType, token);
            foreach (var line in lines)
            {
                await CheckReferenceExistsAsync(transaction, "inventory_product", line.Product, token);
                await using var lookup = Command(transaction, EffectivePriceSql, line.Product, priceType, effectiveFrom);
                Guid previousId;
                string vatCode;
                bool includesVat;
                int discountBasisPoints;
                await using (var row = await lookup.ExecuteReaderAsync(token))
                {
                    if (!await row.ReadAsync(token))
                    {
                        throw Failure(StatusCode.FailedPrecondition, $"Product {line.Product} has no price to revalue on the given date.");
                    }

                    previousId = row.GetGuid(row.GetOrdinal("id"));
                    vatCode = row.GetString(row.GetOrdinal("vat_code"));
                    includesVat = row.GetBoolean(row.GetOrdinal("includes_vat"));
                    discountBasisPoints = row.GetInt32(row.GetOrdinal("discount_basis_points"));
                }

                if (line.ExpectedPrice is { } expected && previousId != expected)
                {
                    throw Failure(StatusCode.Aborted, $"The price of product {line.Product} changed after it was read.");
                }

                var priceId = Guid.CreateVersion7();
                await using var publish = Command(transaction, """
                    INSERT INTO inventory_product_price (id, product_id, price_type_id, source_system, source_id,
                        amount_kopecks, vat_code, includes_vat, effective_from, revaluation_id, previous_price_id, discount_basis_points)
                    VALUES ($1, $2, $3, 'local', $1::text, $4, $5, $6, $7, $8, $9, $10);
                    """, priceId, line.Product, priceType, line.AmountKopecks, vatCode, includesVat, effectiveFrom, id, previousId, discountBasisPoints);
                await publish.ExecuteNonQueryAsync(token);
            }
        }, token);

    public async Task<InventoryDocument> GetDocumentAsync(Guid id, CancellationToken token)
    {
        await using var query = _dataSource.CreateCommand($"""
            SELECT {DocumentColumns}
            FROM inventory_document AS d LEFT JOIN inventory_document AS reversal ON reversal.reverses = d.id
            WHERE d.id = $1;
            """);
        query.Parameters.Add(new NpgsqlParameter { Value = id });
        await using var row = await query.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
        {
            throw Failure(StatusCode.NotFound, "The inventory document does not exist.");
        }

        return ReadDocument(row);
    }

    public async Task<Revaluation> GetRevaluationAsync(Guid id, CancellationToken token)
    {
        await using var query = _dataSource.CreateCommand($"""
            SELECT {DocumentColumns}, price.price_type_id, price.effective_from,
                price.product_id, previous.id, price.id, previous.amount_kopecks, price.amount_kopecks
            FROM inventory_document AS d LEFT JOIN inventory_document AS reversal ON reversal.reverses = d.id
            JOIN inventory_product_price AS price ON price.revaluation_id = d.id
            JOIN inventory_product_price AS previous ON previous.id = price.previous_price_id
            WHERE d.id = $1 ORDER BY price.publication_order;
            """);
        query.Parameters.Add(new NpgsqlParameter { Value = id });
        await using var rows = await query.ExecuteReaderAsync(token);
        if (!await rows.ReadAsync(token))
        {
            throw Failure(StatusCode.NotFound, "The revaluation document does not exist.");
        }

        var result = new Revaluation
        {
            Document = ReadDocument(rows), PriceTypeId = rows.GetGuid(6).ToString(),
            EffectiveFrom = FormatDate(rows.GetFieldValue<DateOnly>(7))
        };
        do
        {
            result.Lines.Add(new RevaluationResultLine
            {
                ProductId = rows.GetGuid(8).ToString(), PreviousPriceId = rows.GetGuid(9).ToString(),
                NewPriceId = rows.GetGuid(10).ToString(), PreviousAmountKopecks = rows.GetInt64(11),
                NewAmountKopecks = rows.GetInt64(12)
            });
        } while (await rows.ReadAsync(token));

        return result;
    }

    private static InventoryDocument ReadDocument(NpgsqlDataReader row) => new()
    {
        Id = row.GetGuid(0).ToString(),
        Kind = row.GetString(1) switch
        {
            "receipt" => InventoryDocumentKind.Receipt,
            "sale" => InventoryDocumentKind.Sale,
            "customer_return" => InventoryDocumentKind.CustomerReturn,
            "supplier_return" => InventoryDocumentKind.SupplierReturn,
            "write_off" => InventoryDocumentKind.WriteOff,
            "transfer" => InventoryDocumentKind.Transfer,
            "inventory_count" => InventoryDocumentKind.InventoryCount,
            "revaluation" => InventoryDocumentKind.Revaluation,
            "reversal" => InventoryDocumentKind.Reversal,
            _ => InventoryDocumentKind.Unspecified
        },
        Status = row.IsDBNull(4) ? InventoryDocumentStatus.Posted : InventoryDocumentStatus.Reversed,
        PostedAtUtc = row.GetDateTime(2).ToString("O", CultureInfo.InvariantCulture),
        ReversesDocumentId = row.IsDBNull(3) ? "" : row.GetGuid(3).ToString(),
        ReversedByDocumentId = row.IsDBNull(4) ? "" : row.GetGuid(4).ToString(),
        ReturnOfDocumentId = row.IsDBNull(5) ? "" : row.GetGuid(5).ToString()
    };
}

internal sealed record RevaluationPriceChange(Guid Product, long AmountKopecks, Guid? ExpectedPrice);

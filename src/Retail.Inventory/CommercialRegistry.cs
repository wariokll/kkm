using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeCommercialRegistryAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 5;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var migration = Command(transaction, """
            CREATE TABLE inventory_counterparty (
                id uuid PRIMARY KEY,
                name text NOT NULL,
                source_system text NOT NULL,
                source_id text NOT NULL,
                tax_id text NOT NULL,
                supplier boolean NOT NULL,
                customer boolean NOT NULL,
                CHECK (supplier OR customer),
                UNIQUE (source_system, source_id)
            );
            ALTER TABLE inventory_document ADD COLUMN counterparty_id uuid REFERENCES inventory_counterparty (id);

            CREATE TABLE inventory_price_type (
                id uuid PRIMARY KEY,
                name text NOT NULL,
                source_system text NOT NULL,
                source_id text NOT NULL,
                UNIQUE (source_system, source_id)
            );
            CREATE TABLE inventory_vat_code (code text PRIMARY KEY);
            CREATE TABLE inventory_vat_rate (
                id uuid PRIMARY KEY,
                code text NOT NULL REFERENCES inventory_vat_code (code),
                name text NOT NULL,
                source_system text NOT NULL,
                source_id text NOT NULL,
                treatment integer NOT NULL CHECK (treatment IN (1, 2)),
                rate_basis_points integer NOT NULL CHECK (rate_basis_points BETWEEN 0 AND 10000),
                effective_from date NOT NULL,
                CHECK (treatment = 1 OR rate_basis_points = 0),
                UNIQUE (code, effective_from),
                UNIQUE (source_system, source_id)
            );
            CREATE TABLE inventory_product_price (
                id uuid PRIMARY KEY,
                product_id uuid NOT NULL REFERENCES inventory_product (id),
                price_type_id uuid NOT NULL REFERENCES inventory_price_type (id),
                source_system text NOT NULL,
                source_id text NOT NULL,
                amount_kopecks bigint NOT NULL CHECK (amount_kopecks >= 0),
                vat_code text NOT NULL REFERENCES inventory_vat_code (code),
                includes_vat boolean NOT NULL,
                effective_from date NOT NULL,
                UNIQUE (product_id, price_type_id, effective_from),
                UNIQUE (source_system, source_id)
            );
            INSERT INTO inventory_schema VALUES (5);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    public Task<AddReferenceReply> AddCounterpartyAsync(Guid actor, ReferenceIdentity reference, string taxId,
        bool supplier, bool customer, CancellationToken token) => WriteAsync(async transaction =>
    {
        object[] parameters = [reference.Id, reference.Name, reference.SourceSystem, reference.SourceId, taxId, supplier, customer];
        await using var insert = Command(transaction, """
            INSERT INTO inventory_counterparty (id, name, source_system, source_id, tax_id, supplier, customer)
            VALUES ($1, $2, $3, $4, $5, $6, $7) ON CONFLICT DO NOTHING RETURNING id;
            """, parameters);
        if (await insert.ExecuteScalarAsync(token) is Guid)
        {
            await audit.AppendAsync(transaction, actor, "inventory.counterparty_added", reference.Id, token);
            return new AddReferenceReply { Id = reference.Id.ToString() };
        }

        await using var replay = Command(transaction, """
            SELECT 1 FROM inventory_counterparty WHERE id = $1 AND name = $2 AND source_system = $3
                AND source_id = $4 AND tax_id = $5 AND supplier = $6 AND customer = $7;
            """, parameters);
        if (await replay.ExecuteScalarAsync(token) is null)
        {
            throw Failure(StatusCode.AlreadyExists, "The counterparty ID or source key is already in use.");
        }

        return new AddReferenceReply { Id = reference.Id.ToString(), Duplicate = true };
    }, token);

    public async Task<ListCounterpartiesReply> ListCounterpartiesAsync(CounterpartyRole role, CancellationToken token)
    {
        await using var query = _dataSource.CreateCommand("""
            SELECT id, name, source_system, source_id, tax_id, supplier, customer FROM inventory_counterparty
            WHERE (NOT $1 OR supplier) AND (NOT $2 OR customer)
            ORDER BY name, id;
            """);
        query.Parameters.Add(new NpgsqlParameter { Value = role == CounterpartyRole.Supplier });
        query.Parameters.Add(new NpgsqlParameter { Value = role == CounterpartyRole.Customer });
        await using var rows = await query.ExecuteReaderAsync(token);
        var reply = new ListCounterpartiesReply();
        while (await rows.ReadAsync(token))
        {
            reply.Counterparties.Add(ReadCounterparty(rows));
        }

        return reply;
    }

    public async Task<GetDocumentCounterpartyReply> GetDocumentCounterpartyAsync(Guid document, CancellationToken token)
    {
        await using var query = _dataSource.CreateCommand("""
            SELECT c.id, c.name, c.source_system, c.source_id, c.tax_id, c.supplier, c.customer
            FROM inventory_document AS d
            LEFT JOIN inventory_document AS original ON original.id = d.reverses
            LEFT JOIN inventory_counterparty AS c ON c.id = COALESCE(d.counterparty_id, original.counterparty_id)
            WHERE d.id = $1;
            """);
        query.Parameters.Add(new NpgsqlParameter { Value = document });
        await using var row = await query.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
        {
            throw Failure(StatusCode.NotFound, "The stock document does not exist.");
        }

        var reply = new GetDocumentCounterpartyReply { DocumentId = document.ToString() };
        if (!row.IsDBNull(0))
        {
            reply.Counterparty = ReadCounterparty(row);
        }

        return reply;
    }

    public async Task<ListPriceTypesReply> ListPriceTypesAsync(CancellationToken token)
    {
        await using var query = _dataSource.CreateCommand(
            "SELECT id, name, source_system, source_id FROM inventory_price_type ORDER BY name, id;");
        await using var rows = await query.ExecuteReaderAsync(token);
        var reply = new ListPriceTypesReply();
        while (await rows.ReadAsync(token))
        {
            reply.PriceTypes.Add(new PriceType
            {
                Id = rows.GetGuid(0).ToString(), Name = rows.GetString(1),
                SourceSystem = rows.GetString(2), SourceId = rows.GetString(3)
            });
        }

        return reply;
    }

    public Task<AddReferenceReply> AddVatRateAsync(Guid actor, ReferenceIdentity reference, string code,
        VatTreatment treatment, int basisPoints, DateOnly effectiveFrom, CancellationToken token) =>
        WriteAsync(async transaction =>
        {
            await using var ensureCode = Command(transaction,
                "INSERT INTO inventory_vat_code (code) VALUES ($1) ON CONFLICT DO NOTHING;", code);
            await ensureCode.ExecuteNonQueryAsync(token);
            object[] parameters = [reference.Id, code, reference.Name, reference.SourceSystem, reference.SourceId,
                (int)treatment, basisPoints, effectiveFrom];
            await using var insert = Command(transaction, """
                INSERT INTO inventory_vat_rate (id, code, name, source_system, source_id, treatment, rate_basis_points, effective_from)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8) ON CONFLICT DO NOTHING RETURNING id;
                """, parameters);
            if (await insert.ExecuteScalarAsync(token) is Guid)
            {
                await audit.AppendAsync(transaction, actor, "inventory.vat_rate_added", reference.Id, token);
                return new AddReferenceReply { Id = reference.Id.ToString() };
            }

            await using var replay = Command(transaction, """
                SELECT 1 FROM inventory_vat_rate WHERE id = $1 AND code = $2 AND name = $3
                    AND source_system = $4 AND source_id = $5 AND treatment = $6 AND rate_basis_points = $7
                    AND effective_from = $8;
                """, parameters);
            if (await replay.ExecuteScalarAsync(token) is null)
            {
                throw Failure(StatusCode.AlreadyExists, "The VAT rate ID, source key or effective date for this code is already in use.");
            }

            return new AddReferenceReply { Id = reference.Id.ToString(), Duplicate = true };
        }, token);

    public async Task<ListVatRatesReply> ListVatRatesAsync(string code, CancellationToken token)
    {
        await using var query = _dataSource.CreateCommand("""
            SELECT id, code, name, source_system, source_id, treatment, rate_basis_points, effective_from
            FROM inventory_vat_rate WHERE $1 = '' OR code = $1 ORDER BY code, effective_from;
            """);
        query.Parameters.Add(new NpgsqlParameter { Value = code });
        await using var rows = await query.ExecuteReaderAsync(token);
        var reply = new ListVatRatesReply();
        while (await rows.ReadAsync(token))
        {
            reply.Rates.Add(ReadVatRate(rows, 0));
        }

        return reply;
    }

    public Task<AddReferenceReply> SetProductPriceAsync(Guid actor, Guid id, Guid product, Guid priceType,
        DateOnly effectiveFrom, ProductPrice input, CancellationToken token) => WriteAsync(async transaction =>
    {
        await CheckReferenceExistsAsync(transaction, "inventory_product", product, token);
        await CheckReferenceExistsAsync(transaction, "inventory_price_type", priceType, token);
        await using var rate = Command(transaction, """
            SELECT 1 FROM inventory_vat_rate WHERE code = $1 AND effective_from <= $2 LIMIT 1;
            """, input.VatCode, effectiveFrom);
        if (await rate.ExecuteScalarAsync(token) is null)
        {
            throw Failure(StatusCode.FailedPrecondition, "No VAT rate is in effect for this code on the price start date.");
        }

        object[] parameters = [id, product, priceType, input.SourceSystem, input.SourceId, input.AmountKopecks,
            input.VatCode, input.IncludesVat, effectiveFrom, input.DiscountBasisPoints];
        await using var insert = Command(transaction, """
            INSERT INTO inventory_product_price (id, product_id, price_type_id, source_system, source_id,
                amount_kopecks, vat_code, includes_vat, effective_from, discount_basis_points)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10) ON CONFLICT DO NOTHING RETURNING id;
            """, parameters);
        if (await insert.ExecuteScalarAsync(token) is Guid)
        {
            await audit.AppendAsync(transaction, actor, "inventory.product_price_set", id, token);
            return new AddReferenceReply { Id = id.ToString() };
        }

        await using var replay = Command(transaction, """
            SELECT 1 FROM inventory_product_price WHERE id = $1 AND product_id = $2 AND price_type_id = $3
                AND source_system = $4 AND source_id = $5 AND amount_kopecks = $6 AND vat_code = $7
                AND includes_vat = $8 AND effective_from = $9 AND discount_basis_points = $10;
            """, parameters);
        if (await replay.ExecuteScalarAsync(token) is null)
        {
            throw Failure(StatusCode.AlreadyExists, "The price ID, source key or effective date for this price type is already in use.");
        }

        return new AddReferenceReply { Id = id.ToString(), Duplicate = true };
    }, token);

    internal static readonly string EffectiveProductPriceWithVatSql = $"""
            WITH price AS (
                {EffectivePriceSql}
            )
            SELECT p.id, p.product_id, p.price_type_id, p.source_system, p.source_id, p.amount_kopecks,
                p.vat_code, p.includes_vat, p.effective_from, p.discount_basis_points,
                r.id, r.code, r.name, r.source_system, r.source_id, r.treatment, r.rate_basis_points, r.effective_from
            FROM price AS p
            JOIN LATERAL (
                SELECT * FROM inventory_vat_rate WHERE code = p.vat_code AND effective_from <= $3
                ORDER BY effective_from DESC LIMIT 1
            ) AS r ON true;
            """;

    public async Task<GetProductPriceReply> GetProductPriceAsync(Guid product, Guid priceType, DateOnly asOf,
        CancellationToken token)
    {
        await using var query = _dataSource.CreateCommand(EffectiveProductPriceWithVatSql);
        query.Parameters.Add(new NpgsqlParameter { Value = product });
        query.Parameters.Add(new NpgsqlParameter { Value = priceType });
        query.Parameters.Add(new NpgsqlParameter { Value = asOf });
        await using var row = await query.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
        {
            throw Failure(StatusCode.NotFound, "There is no product price in effect on the requested date.");
        }

        return new GetProductPriceReply
        {
            Price = new ProductPrice
            {
                Id = row.GetGuid(0).ToString(), ProductId = row.GetGuid(1).ToString(), PriceTypeId = row.GetGuid(2).ToString(),
                SourceSystem = row.GetString(3), SourceId = row.GetString(4), AmountKopecks = row.GetInt64(5),
                VatCode = row.GetString(6), IncludesVat = row.GetBoolean(7), EffectiveFrom = FormatDate(row.GetFieldValue<DateOnly>(8)),
                DiscountBasisPoints = row.GetInt32(9)
            },
            SupportsDiscountPreservingRevaluation = true,
            VatRate = ReadVatRate(row, 10)
        };
    }

    private static Counterparty ReadCounterparty(NpgsqlDataReader row) => new()
    {
        Id = row.GetGuid(0).ToString(), Name = row.GetString(1), SourceSystem = row.GetString(2),
        SourceId = row.GetString(3), TaxId = row.GetString(4), Supplier = row.GetBoolean(5), Customer = row.GetBoolean(6)
    };

    private static VatRate ReadVatRate(NpgsqlDataReader row, int offset) => new()
    {
        Id = row.GetGuid(offset).ToString(), Code = row.GetString(offset + 1), Name = row.GetString(offset + 2),
        SourceSystem = row.GetString(offset + 3), SourceId = row.GetString(offset + 4),
        Treatment = (VatTreatment)row.GetInt32(offset + 5), RateBasisPoints = row.GetInt32(offset + 6),
        EffectiveFrom = FormatDate(row.GetFieldValue<DateOnly>(offset + 7))
    };

    private static async Task CheckCounterpartyRoleAsync(NpgsqlTransaction transaction, Guid party, string documentKind,
        CancellationToken token)
    {
        await using var query = Command(transaction, """
            SELECT CASE WHEN $2 = 'receipt' THEN supplier ELSE customer END
            FROM inventory_counterparty WHERE id = $1;
            """, party, documentKind);
        var role = await query.ExecuteScalarAsync(token);
        if (role is null)
        {
            throw Failure(StatusCode.NotFound, "The counterparty does not exist.");
        }

        if (role is false)
        {
            throw Failure(StatusCode.FailedPrecondition, "The counterparty role does not match the document.");
        }
    }
}

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Google.Protobuf;
using Npgsql;
using Retail.Inventory;
using Retail.Inventory.V1;

internal sealed record FixtureSettings(string Database, string Token, string ClockFile, FixtureAdminGrant? MarkdownAdmin)
{
    private static readonly TimeZoneInfo WarehouseZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");

    public byte[] TokenHash => SHA256.HashData(Encoding.ASCII.GetBytes(Token));
    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(
        DateTimeOffset.ParseExact(File.ReadAllText(ClockFile).Trim(), "yyyy-MM-dd'T'HH:mm:ss'Z'",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal), WarehouseZone).DateTime);

    public static string ReadToken()
    {
        var token = Environment.GetEnvironmentVariable("EXACT_LOT_FIXTURE_TOKEN") ?? "";
        if (!Regex.IsMatch(token, "\\A[0-9a-f]{64}\\z"))
            throw new InvalidOperationException("Set a one-use 256-bit lower-case hex fixture token.");
        return token;
    }

    public static FixtureSettings Read()
    {
        var token = ReadToken();
        var clock = Environment.GetEnvironmentVariable("EXACT_LOT_FIXTURE_CLOCK");
        if (clock is null || !Path.IsPathFullyQualified(clock) || !File.Exists(clock))
            throw new InvalidOperationException("Set the private fixture clock file.");
        var supplied = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("EXACT_LOT_FIXTURE_DATABASE"));
        if (supplied.Host != "127.0.0.1" || !Regex.IsMatch(supplied.Database ?? "", "\\Aretail_exact_fixture_[0-9a-f]{16}\\z") ||
            supplied.Username != "exact_fixture")
            throw new InvalidOperationException("Use a disposable local exact-lot fixture cluster, not a retail database.");
        // Only approved connection properties get forwarded; no ambient production config/search_path overrides.
        var database = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = supplied.Port, Username = "exact_fixture",
            Password = supplied.Password, Database = supplied.Database, SslMode = SslMode.Disable,
            SearchPath = "public", IncludeErrorDetail = false
        };
        return new(database.ConnectionString, token, clock, FixtureAdminGrant.Read(token));
    }
}

internal static class FixtureData
{
    internal const string ProductName = "Synthetic Ordinary SKU";
    internal const int QuantityDecimals = 3; // Seeded SKU has no configured measurement unit.

    internal static readonly Guid Warehouse = Guid.Parse("019b0000-0000-7000-8000-000000000001");
    internal static readonly Guid Register = Guid.Parse("019b0000-0000-7000-8000-000000000002");
    internal static readonly Guid Cashier = Guid.Parse("019b0000-0000-7000-8000-000000000003");
    internal static readonly Guid PriceType = Guid.Parse("019b0000-0000-7000-8000-000000000004");
    internal static readonly Guid Product = Guid.Parse("019b0000-0000-7000-8000-000000000005");
    internal static readonly Guid VatBefore = Guid.Parse("019b0000-0000-7000-8000-000000000006");
    internal static readonly Guid VatAfter = Guid.Parse("019b0000-0000-7000-8000-000000000007");
    internal static readonly Guid PriceBefore = Guid.Parse("019b0000-0000-7000-8000-000000000008");
    internal static readonly Guid PriceAfter = Guid.Parse("019b0000-0000-7000-8000-000000000009");
    internal static readonly Guid Intake = Guid.Parse("019b0000-0000-7000-8000-000000000010");
    internal static readonly Guid MarkdownAdministrator = Guid.Parse("019b0000-0000-7000-8000-000000000011");

    internal static Task ClaimDatabaseAsync(PostgresInventory inventory, FixtureSettings settings, bool create) =>
        inventory.WriteAsync(async transaction =>
        {
            await using var find = PostgresInventory.Command(transaction,
                "SELECT to_regclass('public.exact_fixture_identity') IS NOT NULL;");
            var claimed = await find.ExecuteScalarAsync() is true;
            if (create)
            {
                await using var empty = PostgresInventory.Command(transaction, """
                    SELECT NOT EXISTS (
                        SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                        WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema')
                        AND NOT EXISTS (SELECT 1 FROM pg_namespace
                            WHERE nspname !~ '^pg_' AND nspname NOT IN ('information_schema', 'public'));
                    """);
                if (claimed || await empty.ExecuteScalarAsync() is not true)
                    throw new InvalidOperationException("Fixture enrollment requires a pristine disposable database.");
                await using var createIdentity = PostgresInventory.Command(transaction, """
                    CREATE TABLE exact_fixture_identity (
                        id int PRIMARY KEY CHECK (id = 1),
                        warehouse uuid NOT NULL, register_id uuid NOT NULL, cashier uuid NOT NULL,
                        secret_hash bytea NOT NULL CHECK (octet_length(secret_hash) = 32)
                    );
                    """);
                await createIdentity.ExecuteNonQueryAsync();
                await using var enroll = PostgresInventory.Command(transaction,
                    "INSERT INTO exact_fixture_identity VALUES (1,$1,$2,$3,$4);",
                    Warehouse, Register, Cashier, settings.TokenHash);
                await enroll.ExecuteNonQueryAsync();
            }
            else
            {
                if (!claimed) throw new InvalidOperationException("This is not an enrolled fixture database.");
                await using var validate = PostgresInventory.Command(transaction, """
                    SELECT 1 FROM exact_fixture_identity
                    WHERE id = 1 AND warehouse = $1 AND register_id = $2 AND cashier = $3 AND secret_hash = $4;
                    """, Warehouse, Register, Cashier, settings.TokenHash);
                if (await validate.ExecuteScalarAsync() is null)
                    throw new InvalidOperationException("Fixture enrollment does not match.");
            }
            // Inventory migrations have FKs to the empty journal schema and account id table.
            // A real account schema or a populated journal would make this pool ineligible.
            await using var retail = PostgresInventory.Command(transaction, """
                SELECT to_regclass('public.access_schema') IS NOT NULL
                    OR to_regclass('public.access_session') IS NOT NULL
                    OR to_regclass('public.access_user_role') IS NOT NULL;
                """);
            if (await retail.ExecuteScalarAsync() is true)
                throw new InvalidOperationException("Retail account tables are not allowed in the fixture pool.");
            await using var accountPlaceHolder = PostgresInventory.Command(transaction, """
                CREATE TABLE IF NOT EXISTS access_user (id uuid PRIMARY KEY);
                """);
            await accountPlaceHolder.ExecuteNonQueryAsync();
            await using var accounts = PostgresInventory.Command(transaction, "SELECT 1 FROM access_user LIMIT 1;");
            if (await accounts.ExecuteScalarAsync() is not null)
                throw new InvalidOperationException("Retail accounts are not allowed in the fixture pool.");
            await using var schema = PostgresInventory.Command(transaction,
                "SELECT to_regclass('public.prototype_events') IS NOT NULL;");
            if (await schema.ExecuteScalarAsync() is true)
            {
                await using var journal = PostgresInventory.Command(transaction, "SELECT 1 FROM prototype_events LIMIT 1;");
                if (await journal.ExecuteScalarAsync() is not null)
                    throw new InvalidOperationException("Retail journal events are not allowed in the fixture pool.");
            }
            return true;
        }, CancellationToken.None);

    internal static async Task InitializeAsync(PostgresInventory inventory)
    {
        await inventory.WriteAsync(async transaction =>
        {
            await using var state = PostgresInventory.Command(transaction, """
                CREATE TABLE IF NOT EXISTS exact_fixture_sale (
                    receipt_id uuid PRIMARY KEY,
                    register_id uuid NOT NULL, cashier_id uuid NOT NULL, warehouse_id uuid NOT NULL,
                    price_type_id uuid NOT NULL,
                    canonical_basket bytea NOT NULL,
                    quote bytea NOT NULL,
                    state integer NOT NULL CHECK (state BETWEEN 1 AND 4)
                );
                CREATE TABLE IF NOT EXISTS exact_fixture_hold (
                    receipt_id uuid NOT NULL REFERENCES exact_fixture_sale(receipt_id),
                    lot_id bigint NOT NULL REFERENCES inventory_lot(id),
                    qty bigint NOT NULL CHECK (qty > 0),
                    PRIMARY KEY (receipt_id, lot_id)
                );
                CREATE INDEX IF NOT EXISTS exact_fixture_hold_lot ON exact_fixture_hold(lot_id);
                CREATE TABLE IF NOT EXISTS exact_fixture_lot_markdown (
                    id uuid PRIMARY KEY,
                    lot_id bigint NOT NULL REFERENCES inventory_lot(id),
                    warehouse_id uuid NOT NULL REFERENCES inventory_warehouse(id),
                    product_id uuid NOT NULL REFERENCES inventory_product(id),
                    price_type_id uuid NOT NULL REFERENCES inventory_price_type(id),
                    standard_price_id uuid NOT NULL REFERENCES inventory_product_price(id),
                    unit_amount_kopecks bigint NOT NULL CHECK (unit_amount_kopecks > 0),
                    effective_on date NOT NULL,
                    cancelled_by uuid UNIQUE
                );
                CREATE UNIQUE INDEX IF NOT EXISTS exact_fixture_active_lot_markdown
                    ON exact_fixture_lot_markdown(warehouse_id, product_id, lot_id, price_type_id)
                    WHERE cancelled_by IS NULL;
                CREATE TABLE IF NOT EXISTS exact_fixture_markdown_operation (
                    id uuid PRIMARY KEY, actor uuid NOT NULL, kind text NOT NULL CHECK (kind IN ('apply', 'cancel')),
                    request bytea NOT NULL, reply bytea NOT NULL
                );
                """);
            await state.ExecuteNonQueryAsync();
            return true;
        }, CancellationToken.None);

        var token = CancellationToken.None;
        static ReferenceIdentity Ref(Guid id, string name) => new(id, name, "exact-fixture", name);
        await inventory.AddReferenceAsync(Cashier, ReferenceKind.Warehouse, Ref(Warehouse, "Synthetic Warehouse"), null, "", token);
        await inventory.AddReferenceAsync(Cashier, ReferenceKind.Product, Ref(Product, ProductName), null, "", token);
        await inventory.AddReferenceAsync(Cashier, ReferenceKind.PriceType, Ref(PriceType, "Synthetic Retail Price"), null, "", token);
        await SeedPriceAsync(new(2031, 2, 14), VatBefore, PriceBefore, 1200, 2000, "before");
        await SeedPriceAsync(new(2031, 2, 15), VatAfter, PriceAfter, 2200, 1000, "after");

        var intake = new PostReceiptRequest { DocumentId = Intake.ToString(), WarehouseId = Warehouse.ToString() };
        intake.Lines.Add(new ReceiptLine { ProductId = Product.ToString(), QuantityMilli = 8000, UnitCostKopecks = 700, ExpirationDate = "2031-02-14" });
        intake.Lines.Add(new ReceiptLine { ProductId = Product.ToString(), QuantityMilli = 3000, UnitCostKopecks = 800, ExpirationDate = "2031-02-28" });
        var lines = intake.Lines.Select(line => new IncomingLine(new SaleLineData(Product, line.QuantityMilli),
            line.UnitCostKopecks, DateOnly.ParseExact(line.ExpirationDate, "yyyy-MM-dd", CultureInfo.InvariantCulture))).ToArray();
        await inventory.PostReceiptAsync(Cashier, Intake, Warehouse, null, lines, intake.ToByteArray(), token);

        async Task SeedPriceAsync(DateOnly date, Guid vat, Guid price, long amount, int rate, string source)
        {
            await inventory.AddVatRateAsync(Cashier, Ref(vat, source), "fixture-vat", VatTreatment.Rate, rate, date, token);
            await inventory.SetProductPriceAsync(Cashier, price, Product, PriceType, date,
                new ProductPrice { SourceSystem = "exact-fixture", SourceId = source, AmountKopecks = amount,
                    VatCode = "fixture-vat", IncludesVat = true }, token);
        }
    }
}

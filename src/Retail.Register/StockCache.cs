using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Retail.Inventory.V1;

namespace Retail.Register;

public sealed partial class StockCache
{
    public const int CurrentSchemaVersion = 14;

    private readonly string _connectionString;

    public StockCache(string databasePath, IEnumerable<int>? ageRestrictedGroups = null)
    {
        _ageGroups = new HashSet<int>(ageRestrictedGroups ?? []);
        if (_ageGroups.Any(group => group <= 0))
        {
            throw new ArgumentException("Группы проверки возраста должны быть положительными.", nameof(ageRestrictedGroups));
        }
        _connectionString = RegisterDatabase.ConnectionString(databasePath);
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var schema = connection.CreateCommand();
        schema.Transaction = transaction;
        schema.CommandText = "PRAGMA user_version;";
        var version = (long)schema.ExecuteScalar()!;
        if (version < 0 || version > CurrentSchemaVersion)
        {
            throw new UnsupportedStockCacheSchemaException(version);
        }

        schema.CommandText = """
            CREATE TABLE IF NOT EXISTS stock_cursor (
                server TEXT NOT NULL, warehouse TEXT NOT NULL, epoch TEXT NOT NULL,
                revision INTEGER NOT NULL, last_sync TEXT,
                PRIMARY KEY (server, warehouse)
            );
            CREATE TABLE IF NOT EXISTS cached_stock (
                server TEXT NOT NULL, warehouse TEXT NOT NULL, product TEXT NOT NULL,
                name TEXT NOT NULL, barcode TEXT NOT NULL, quantity_milli INTEGER NOT NULL,
                PRIMARY KEY (server, warehouse, product)
            );
            CREATE INDEX IF NOT EXISTS cached_stock_barcode ON cached_stock(server, warehouse, barcode);
            CREATE TABLE IF NOT EXISTS cached_stock_alias (
                server TEXT NOT NULL, warehouse TEXT NOT NULL, barcode TEXT NOT NULL, product TEXT NOT NULL,
                PRIMARY KEY (server, warehouse, barcode)
            );
            CREATE INDEX IF NOT EXISTS cached_stock_alias_product ON cached_stock_alias(server, warehouse, product);
            """;
        schema.ExecuteNonQuery();
        if (version == 0)
        {
            schema.CommandText = """
                ALTER TABLE cached_stock ADD COLUMN unit_symbol TEXT NOT NULL DEFAULT '';
                PRAGMA user_version = 1;
                """;
            schema.ExecuteNonQuery();
        }

        InitializeCatalog(schema);
        InitializeCashSales(schema);
        InitializeAgeChecks(schema);
        InitializeEgaisCashSales(schema);
        if (version < 2)
        {
            schema.CommandText = """
                ALTER TABLE cash_sale_fiscal ADD COLUMN shift_id TEXT;
                PRAGMA user_version = 2;
                """;
            schema.ExecuteNonQuery();
        }
        if (version < 3)
        {
            schema.CommandText = """
                ALTER TABLE cash_sale ADD COLUMN return_of TEXT REFERENCES cash_sale(receipt_id);
                ALTER TABLE cash_sale ADD COLUMN refund_paid_at TEXT;
                CREATE INDEX cash_sale_return_of ON cash_sale(return_of) WHERE return_of IS NOT NULL;
                PRAGMA user_version = 3;
                """;
            schema.ExecuteNonQuery();
        }
        if (version < 4)
        {
            schema.CommandText = """
                CREATE TABLE cash_return_approval (
                    receipt_id TEXT PRIMARY KEY NOT NULL REFERENCES cash_sale(receipt_id),
                    approval BLOB NOT NULL
                );
                PRAGMA user_version = 4;
                """;
            schema.ExecuteNonQuery();
        }
        if (version < 5)
        {
            schema.CommandText = """
                CREATE TABLE register_offline_access (
                    server TEXT NOT NULL, login TEXT NOT NULL, encrypted_access BLOB NOT NULL,
                    PRIMARY KEY (server, login)
                );
                CREATE TABLE register_warehouses (
                    server TEXT PRIMARY KEY NOT NULL, warehouses BLOB NOT NULL, selected_warehouse TEXT
                );
                PRAGMA user_version = 5;
                """;
            schema.ExecuteNonQuery();
        }
        if (version < 6)
        {
            schema.CommandText = """
                CREATE TABLE held_basket (
                    receipt_id TEXT PRIMARY KEY NOT NULL,
                    server TEXT NOT NULL, cashier_id TEXT NOT NULL, warehouse_id TEXT NOT NULL,
                    price_type_id TEXT NOT NULL, catalog_epoch TEXT NOT NULL,
                    revision INTEGER NOT NULL CHECK (revision > 0),
                    updated_at TEXT NOT NULL,
                    status TEXT NOT NULL CHECK (status IN ('held', 'cancelled', 'paid')),
                    lines BLOB,
                    CHECK ((status = 'held') = (lines IS NOT NULL))
                );
                CREATE INDEX held_basket_cashier ON held_basket(server, cashier_id, updated_at) WHERE status = 'held';
                PRAGMA user_version = 6;
                """;
            schema.ExecuteNonQuery();
        }
        if (version < 7)
        {
            schema.CommandText = """
                CREATE TABLE cached_bonus_card (
                    server TEXT NOT NULL, epoch TEXT NOT NULL, code TEXT NOT NULL, card BLOB NOT NULL,
                    PRIMARY KEY (server, epoch, code)
                );
                ALTER TABLE held_basket ADD COLUMN bonus_card BLOB;
                ALTER TABLE cash_sale ADD COLUMN bonus_delta_kopecks INTEGER;
                PRAGMA user_version = 7;
                """;
            schema.ExecuteNonQuery();
        }
        if (version < 8)
        {
            schema.CommandText = """
                CREATE TABLE pending_bonus_payment (
                    receipt_id TEXT PRIMARY KEY NOT NULL, reservation_id TEXT NOT NULL,
                    server TEXT NOT NULL, cashier_id TEXT NOT NULL, register_id TEXT NOT NULL,
                    epoch TEXT NOT NULL, amount_kopecks INTEGER NOT NULL CHECK (amount_kopecks > 0)
                );
                CREATE INDEX pending_bonus_cashier ON pending_bonus_payment(server, cashier_id, epoch);
                PRAGMA user_version = 8;
                """;
            schema.ExecuteNonQuery();
        }
        if (version < 9)
        {
            connection.CreateFunction("retail_receipt_checksum", (byte[] payload) => SHA256.HashData(payload), isDeterministic: true);
            schema.CommandText = """
                ALTER TABLE cash_sale ADD COLUMN event_sha256 BLOB;
                UPDATE cash_sale SET event_sha256 = retail_receipt_checksum(event) WHERE journal_sequence IS NULL;
                PRAGMA user_version = 9;
                """;
            schema.ExecuteNonQuery();
        }
        if (version < 10)
        {
            schema.CommandText = """
                CREATE TABLE pending_card_sale (
                    receipt_id TEXT PRIMARY KEY NOT NULL, operation_id TEXT NOT NULL UNIQUE,
                    server TEXT NOT NULL, cashier_id TEXT NOT NULL, shift_id TEXT NOT NULL UNIQUE,
                    held_revision INTEGER, receipt BLOB NOT NULL
                );
                PRAGMA user_version = 10;
                """;
            schema.ExecuteNonQuery();
        }
        if (version < 11)
        {
            schema.CommandText = """
                ALTER TABLE pending_card_sale ADD COLUMN return_approval BLOB;
                PRAGMA user_version = 11;
                """;
            schema.ExecuteNonQuery();
        }
        if (version < 12)
        {
            schema.CommandText = """
                ALTER TABLE pending_card_sale ADD COLUMN receipt_key_id TEXT;
                ALTER TABLE pending_card_sale ADD COLUMN receipt_signature BLOB;
                PRAGMA user_version = 12;
                """;
            schema.ExecuteNonQuery();
        }
        if (version < 13)
        {
            InitializeCatalogNameSearch(connection, schema);
        }
        if (version < CurrentSchemaVersion)
        {
            schema.CommandText = $"""
                ALTER TABLE cash_sale ADD COLUMN queue_created_at_utc_ms INTEGER;
                CREATE INDEX cash_queue_rejected
                    ON cash_sale(server, cashier_id, sequence, receipt_id)
                    WHERE journal_sequence IS NULL AND last_rejection IS NOT NULL;
                PRAGMA user_version = {CurrentSchemaVersion};
                """;
            schema.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public IReadOnlyList<StockItem> Find(string server, string warehouse, string term) =>
        Find(server, warehouse, term, 0, 40);

    public IReadOnlyList<StockItem> Find(string server, string warehouse, string term, int offset, int limit)
    {
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        using var connection = Open();
        using var query = ScopedCommand(connection, null, server, warehouse);
        var barcode = term.Length != 0 && term.All(char.IsAsciiDigit);
        if (!barcode)
        {
            connection.CreateFunction<string, string, bool>("contains_term",
                (name, value) => name.Contains(value, StringComparison.OrdinalIgnoreCase), isDeterministic: true);
        }

        query.CommandText = barcode
            ? """
                SELECT s.product, s.name, $term, s.quantity_milli, s.unit_symbol
                FROM cached_stock AS s
                JOIN (
                    SELECT product FROM cached_stock
                    WHERE server = $server AND warehouse = $warehouse AND barcode = $term
                    UNION
                    SELECT product FROM cached_stock_alias
                    WHERE server = $server AND warehouse = $warehouse AND barcode = $term
                ) AS matched ON matched.product = s.product
                WHERE s.server = $server AND s.warehouse = $warehouse ORDER BY s.product LIMIT $limit OFFSET $offset;
                """
            : """
                SELECT product, name, barcode, quantity_milli, unit_symbol FROM cached_stock
                WHERE server = $server AND warehouse = $warehouse AND contains_term(name, $term)
                ORDER BY name, product LIMIT $limit OFFSET $offset;
                """;
        query.Parameters.AddWithValue("$term", term);
        query.Parameters.AddWithValue("$limit", limit);
        query.Parameters.AddWithValue("$offset", offset);
        var result = new List<StockItem>();
        using var rows = query.ExecuteReader();
        while (rows.Read())
        {
            result.Add(new StockItem
            {
                ProductId = rows.GetString(0),
                Name = rows.GetString(1),
                Barcode = rows.GetString(2),
                QuantityMilli = rows.GetInt64(3),
                UnitSymbol = rows.GetString(4)
            });
        }

        return result;
    }

    public DateTimeOffset? LastSync(string server, string warehouse) => ReadCursor(server, warehouse).LastSync;

    internal StockCursor ReadCursor(string server, string warehouse)
    {
        using var connection = Open();
        return ReadCursor(connection, null, server, warehouse);
    }

    internal bool ApplyPage(string server, string warehouse, StockCursor expected, SyncStockReply page)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var actual = ReadCursor(connection, transaction, server, warehouse);
        if (actual.Epoch != expected.Epoch || actual.Revision != expected.Revision)
        {
            return false;
        }

        DateTimeOffset? lastSync = null;
        if (page.ResetRequired)
        {
            using var clear = ScopedCommand(connection, transaction, server, warehouse);
            clear.CommandText = """
                DELETE FROM cached_stock WHERE server = $server AND warehouse = $warehouse;
                DELETE FROM cached_stock_alias WHERE server = $server AND warehouse = $warehouse;
                """;
            clear.ExecuteNonQuery();
        }
        else
        {
            using var write = ScopedCommand(connection, transaction, server, warehouse);
            write.CommandText = """
                INSERT INTO cached_stock (server, warehouse, product, name, barcode, quantity_milli, unit_symbol)
                VALUES ($server, $warehouse, $product, $name, $barcode, $quantity, $unit)
                ON CONFLICT (server, warehouse, product) DO UPDATE SET
                    name = excluded.name, barcode = excluded.barcode, quantity_milli = excluded.quantity_milli,
                    unit_symbol = excluded.unit_symbol;
                """;
            var product = write.Parameters.Add("$product", SqliteType.Text);
            var name = write.Parameters.Add("$name", SqliteType.Text);
            var barcode = write.Parameters.Add("$barcode", SqliteType.Text);
            var quantity = write.Parameters.Add("$quantity", SqliteType.Integer);
            var unit = write.Parameters.Add("$unit", SqliteType.Text);
            using var clearAliases = ScopedCommand(connection, transaction, server, warehouse);
            clearAliases.CommandText =
                "DELETE FROM cached_stock_alias WHERE server = $server AND warehouse = $warehouse AND product = $product;";
            var clearedProduct = clearAliases.Parameters.Add("$product", SqliteType.Text);
            using var writeAlias = ScopedCommand(connection, transaction, server, warehouse);
            writeAlias.CommandText = """
                INSERT INTO cached_stock_alias (server, warehouse, product, barcode)
                VALUES ($server, $warehouse, $product, $barcode)
                ON CONFLICT (server, warehouse, barcode) DO UPDATE SET product = excluded.product;
                """;
            var aliasProduct = writeAlias.Parameters.Add("$product", SqliteType.Text);
            var aliasBarcode = writeAlias.Parameters.Add("$barcode", SqliteType.Text);
            foreach (var item in page.Items)
            {
                product.Value = item.ProductId;
                name.Value = item.Name;
                barcode.Value = item.Barcode;
                quantity.Value = item.QuantityMilli;
                unit.Value = item.UnitSymbol;
                write.ExecuteNonQuery();
                clearedProduct.Value = aliasProduct.Value = item.ProductId;
                clearAliases.ExecuteNonQuery();
                foreach (var alias in item.Barcodes)
                {
                    if (alias == item.Barcode)
                    {
                        continue;
                    }

                    aliasBarcode.Value = alias;
                    writeAlias.ExecuteNonQuery();
                }
            }

            lastSync = page.HasMore ? actual.LastSync : DateTimeOffset.UtcNow;
        }

        using var cursor = ScopedCommand(connection, transaction, server, warehouse);
        cursor.CommandText = """
            INSERT INTO stock_cursor(server, warehouse, epoch, revision, last_sync)
            VALUES ($server, $warehouse, $epoch, $revision, $sync)
            ON CONFLICT (server, warehouse) DO UPDATE SET
                epoch = excluded.epoch, revision = excluded.revision, last_sync = excluded.last_sync;
            """;
        cursor.Parameters.AddWithValue("$epoch", page.CacheEpoch);
        cursor.Parameters.AddWithValue("$revision", page.ResetRequired ? 0 : page.NextRevision);
        cursor.Parameters.AddWithValue("$sync", (object?)lastSync?.ToString("O") ?? DBNull.Value);
        cursor.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            RegisterDatabase.Open(connection);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static StockCursor ReadCursor(SqliteConnection connection, SqliteTransaction? transaction,
        string server, string warehouse)
    {
        using var query = ScopedCommand(connection, transaction, server, warehouse);
        query.CommandText = "SELECT epoch, revision, last_sync FROM stock_cursor WHERE server = $server AND warehouse = $warehouse;";
        using var row = query.ExecuteReader();
        return row.Read()
            ? new StockCursor(row.GetString(0), row.GetInt64(1), row.IsDBNull(2) ? null
                : DateTimeOffset.ParseExact(row.GetString(2), "O", CultureInfo.InvariantCulture))
            : new StockCursor("", 0, null);
    }

    private static SqliteCommand ScopedCommand(SqliteConnection connection, SqliteTransaction? transaction,
        string server, string warehouse)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$server", server);
        command.Parameters.AddWithValue("$warehouse", warehouse);
        return command;
    }
}

internal sealed record StockCursor(string Epoch, long Revision, DateTimeOffset? LastSync);

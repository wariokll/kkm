using System.Globalization;
using Google.Protobuf;
using Microsoft.Data.Sqlite;
using Retail.Inventory.V1;

namespace Retail.Register;

public sealed partial class StockCache
{
    private static void InitializeCatalog(SqliteCommand schema)
    {
        schema.CommandText = """
            CREATE TABLE IF NOT EXISTS catalog_cursor (
                server TEXT PRIMARY KEY, epoch TEXT NOT NULL, revision INTEGER NOT NULL, ready INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS cached_catalog (
                server TEXT NOT NULL, kind INTEGER NOT NULL, entity_key TEXT NOT NULL, payload BLOB NOT NULL,
                name TEXT NOT NULL, product TEXT NOT NULL, price_type TEXT NOT NULL, vat_code TEXT NOT NULL,
                effective_from TEXT NOT NULL, publication_order INTEGER NOT NULL,
                PRIMARY KEY (server, kind, entity_key)
            );
            CREATE INDEX IF NOT EXISTS cached_catalog_price
                ON cached_catalog(server, kind, product, price_type, effective_from DESC, publication_order DESC);
            CREATE INDEX IF NOT EXISTS cached_catalog_vat
                ON cached_catalog(server, kind, vat_code, effective_from DESC);
            CREATE TABLE IF NOT EXISTS pending_catalog (
                server TEXT NOT NULL, kind INTEGER NOT NULL, entity_key TEXT NOT NULL, payload BLOB NOT NULL,
                name TEXT NOT NULL, product TEXT NOT NULL, price_type TEXT NOT NULL, vat_code TEXT NOT NULL,
                effective_from TEXT NOT NULL, publication_order INTEGER NOT NULL, removed INTEGER NOT NULL,
                PRIMARY KEY (server, kind, entity_key)
            );
            """;
        schema.ExecuteNonQuery();
    }

    private static void InitializeCatalogNameSearch(SqliteConnection connection, SqliteCommand schema)
    {
        connection.CreateFunction<string, string>("retail_search_name", name => name.ToUpperInvariant(), isDeterministic: true);
        schema.CommandText = """
            DROP INDEX IF EXISTS cached_catalog_name;
            ALTER TABLE cached_catalog ADD COLUMN search_name TEXT NOT NULL DEFAULT '';
            ALTER TABLE pending_catalog ADD COLUMN search_name TEXT NOT NULL DEFAULT '';
            UPDATE cached_catalog SET search_name = retail_search_name(name) WHERE name <> '';
            UPDATE pending_catalog SET search_name = retail_search_name(name) WHERE name <> '';
            CREATE INDEX cached_catalog_name
                ON cached_catalog(server, kind, name, entity_key, search_name);
            PRAGMA user_version = 13;
            """;
        schema.ExecuteNonQuery();
    }

    public bool HasCatalog(string server) => ReadCatalogCursor(server).Ready;

    public bool HasCatalogStockSnapshot(string server, string warehouse)
    {
        using var connection = Open();
        using var query = ScopedCommand(connection, null, server, warehouse);
        query.CommandText = """
            SELECT EXISTS (
                SELECT 1 FROM stock_cursor AS stock JOIN catalog_cursor AS catalog
                    ON stock.server = catalog.server AND stock.epoch = catalog.epoch
                WHERE stock.server = $server AND stock.warehouse = $warehouse AND stock.last_sync IS NOT NULL
            );
            """;
        return (long)query.ExecuteScalar()! != 0;
    }

    public ProductDetails? FindCatalogProduct(string server, string barcode)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var product = ReadCatalogProduct(connection, transaction, server, barcode, byBarcode: true);
        if (product is null)
        {
            return null;
        }

        using var barcodes = CatalogCommand(connection, transaction, server, """
            SELECT payload FROM cached_catalog WHERE server = $server AND kind = $kind AND product = $product
            ORDER BY entity_key;
            """);
        barcodes.Parameters.AddWithValue("$kind", (int)CatalogChange.EntityOneofCase.Barcode);
        barcodes.Parameters.AddWithValue("$product", product.Id);
        using var codes = barcodes.ExecuteReader();
        while (codes.Read())
        {
            product.Barcodes.Add(ParseCatalog(codes, 0).Barcode.Barcode);
        }

        return product;
    }

    private static ProductDetails? ReadCatalogProduct(SqliteConnection connection, SqliteTransaction transaction,
        string server, string key, bool byBarcode)
    {
        using var lookup = CatalogCommand(connection, transaction, server, """
            SELECT p.payload, u.payload
            FROM cached_catalog AS p
            JOIN catalog_cursor AS cursor ON cursor.server = p.server AND cursor.ready = 1
            LEFT JOIN cached_catalog AS u ON u.server = p.server AND u.kind = $unitKind AND u.entity_key = p.product
            WHERE p.server = $server AND p.kind = $productKind AND p.entity_key = CASE WHEN $byBarcode THEN (
                SELECT b.product FROM cached_catalog AS b
                WHERE b.server = $server AND b.kind = $barcodeKind AND b.entity_key = $key
            ) ELSE $key END;
            """);
        lookup.Parameters.AddWithValue("$productKind", (int)CatalogChange.EntityOneofCase.Product);
        lookup.Parameters.AddWithValue("$unitKind", (int)CatalogChange.EntityOneofCase.Unit);
        lookup.Parameters.AddWithValue("$barcodeKind", (int)CatalogChange.EntityOneofCase.Barcode);
        lookup.Parameters.AddWithValue("$byBarcode", byBarcode);
        lookup.Parameters.AddWithValue("$key", key);
        using var row = lookup.ExecuteReader();
        if (!row.Read())
        {
            return null;
        }

        var product = ParseCatalog(row, 0).Product;
        if (!row.IsDBNull(1))
        {
            product.Unit = ParseCatalog(row, 1).Unit;
        }

        return product;
    }

    public IReadOnlyList<PriceType> ListCatalogPriceTypes(string server)
    {
        using var connection = Open();
        using var query = CatalogCommand(connection, null, server, """
            SELECT p.payload FROM cached_catalog AS p
            JOIN catalog_cursor AS cursor ON cursor.server = p.server AND cursor.ready = 1
            WHERE p.server = $server AND p.kind = $kind
            ORDER BY p.entity_key;
            """);
        query.Parameters.AddWithValue("$kind", (int)CatalogChange.EntityOneofCase.PriceType);
        using var rows = query.ExecuteReader();
        var result = new List<PriceType>();
        while (rows.Read())
        {
            result.Add(ParseCatalog(rows, 0).PriceType);
        }

        return result.OrderBy(type => type.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public IReadOnlyList<StockItem> FindCatalogStock(string server, string warehouse, string term) =>
        FindCatalogStock(server, warehouse, term, 0, 40);

    public IReadOnlyList<StockItem> FindCatalogStock(string server, string warehouse, string term, int offset, int limit)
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

        var filter = barcode
            ? """
                p.entity_key = (SELECT product FROM cached_catalog
                    WHERE server = $server AND kind = $barcodeKind AND entity_key = $term)
                """
            : "CASE WHEN instr(p.search_name, $folded) > 0 THEN contains_term(p.name, $term) ELSE 0 END";
        query.CommandText = $"""
            WITH matches AS (
                SELECT p.entity_key, p.name
                FROM cached_catalog AS p
                WHERE p.server = $server AND p.kind = $productKind AND {filter}
                ORDER BY p.name, p.entity_key LIMIT $limit OFFSET $offset
            )
            SELECT p.payload, COALESCE(s.quantity_milli, 0), u.payload
            FROM matches
            JOIN cached_catalog AS p ON p.server = $server AND p.kind = $productKind AND p.entity_key = matches.entity_key
            JOIN catalog_cursor AS catalog ON catalog.server = p.server AND catalog.ready = 1
            LEFT JOIN stock_cursor AS stock
                ON stock.server = p.server AND stock.warehouse = $warehouse AND stock.epoch = catalog.epoch
            LEFT JOIN cached_stock AS s
                ON s.server = stock.server AND s.warehouse = stock.warehouse AND s.product = p.entity_key
            LEFT JOIN cached_catalog AS u ON u.server = p.server AND u.kind = $unitKind AND u.entity_key = p.product
            ORDER BY matches.name, matches.entity_key;
            """;
        query.Parameters.AddWithValue("$productKind", (int)CatalogChange.EntityOneofCase.Product);
        query.Parameters.AddWithValue("$unitKind", (int)CatalogChange.EntityOneofCase.Unit);
        if (barcode)
        {
            query.Parameters.AddWithValue("$barcodeKind", (int)CatalogChange.EntityOneofCase.Barcode);
        }
        else
        {
            query.Parameters.AddWithValue("$folded", term.ToUpperInvariant());
        }

        query.Parameters.AddWithValue("$term", term);
        query.Parameters.AddWithValue("$limit", limit);
        query.Parameters.AddWithValue("$offset", offset);
        using var rows = query.ExecuteReader();
        var result = new List<StockItem>();
        while (rows.Read())
        {
            var product = ParseCatalog(rows, 0).Product;
            result.Add(new StockItem
            {
                ProductId = product.Id, Name = product.Name, Barcode = barcode ? term : product.PrimaryBarcode,
                QuantityMilli = rows.GetInt64(1), UnitSymbol = rows.IsDBNull(2) ? "" : ParseCatalog(rows, 2).Unit.Symbol
            });
        }

        return result;
    }

    public GetProductPriceReply? FindCatalogPrice(string server, string productId, string priceTypeId, DateOnly asOf)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        if (!ReadCatalogCursor(connection, transaction, server).Ready)
        {
            return null;
        }

        return ReadCatalogPrice(connection, transaction, server, productId, priceTypeId, asOf);
    }

    internal (string Epoch, ProductDetails? Product, GetProductPriceReply? Quote) ReadSaleQuote(string server, string key,
        bool byBarcode, string priceTypeId, DateOnly asOf)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var epoch = ReadCatalogCursor(connection, transaction, server).Epoch;
        var product = ReadCatalogProduct(connection, transaction, server, key, byBarcode);
        return (epoch, product, product is null ? null
            : ReadCatalogPrice(connection, transaction, server, product.Id, priceTypeId, asOf));
    }

    internal (string Epoch, ProductDetails? Product) FindMarkingProduct(string server, string gtin)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var epoch = ReadCatalogCursor(connection, transaction, server).Epoch;
        ProductDetails? product = null;
        foreach (var barcodeLength in (ReadOnlySpan<int>)[14, 13, 12, 8])
        {
            var prefixLength = gtin.Length - barcodeLength;
            if (gtin.AsSpan(0, prefixLength).IndexOfAnyExcept('0') >= 0)
            {
                break;
            }

            var candidate = ReadCatalogProduct(connection, transaction, server, gtin[prefixLength..], byBarcode: true);
            if (candidate is null)
            {
                continue;
            }
            if (product is not null && product.Id != candidate.Id)
            {
                throw new BasketException(BasketError.MarkingGtinAmbiguous);
            }

            product = candidate;
        }

        return (epoch, product);
    }

    private static GetProductPriceReply? ReadCatalogPrice(SqliteConnection connection, SqliteTransaction transaction,
        string server, string productId, string priceTypeId, DateOnly asOf)
    {
        var date = asOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        using var priceQuery = CatalogCommand(connection, transaction, server, """
            SELECT payload FROM cached_catalog
            WHERE server = $server AND kind = $kind AND product = $product AND price_type = $type
                AND effective_from <= $day
            ORDER BY effective_from DESC, publication_order DESC LIMIT 1;
            """);
        priceQuery.Parameters.AddWithValue("$kind", (int)CatalogChange.EntityOneofCase.Price);
        priceQuery.Parameters.AddWithValue("$product", productId);
        priceQuery.Parameters.AddWithValue("$type", priceTypeId);
        priceQuery.Parameters.AddWithValue("$day", date);
        if (priceQuery.ExecuteScalar() is not byte[] priceBytes)
        {
            return null;
        }

        var price = CatalogChange.Parser.ParseFrom(priceBytes).Price;
        using var vatQuery = CatalogCommand(connection, transaction, server, """
            SELECT payload FROM cached_catalog
            WHERE server = $server AND kind = $kind AND vat_code = $code AND effective_from <= $day
            ORDER BY effective_from DESC LIMIT 1;
            """);
        vatQuery.Parameters.AddWithValue("$kind", (int)CatalogChange.EntityOneofCase.VatRate);
        vatQuery.Parameters.AddWithValue("$code", price.VatCode);
        vatQuery.Parameters.AddWithValue("$day", date);
        return vatQuery.ExecuteScalar() is byte[] vatBytes
            ? new GetProductPriceReply { Price = price, VatRate = CatalogChange.Parser.ParseFrom(vatBytes).VatRate }
            : null;
    }

    internal CatalogCursor ReadCatalogCursor(string server)
    {
        using var connection = Open();
        return ReadCatalogCursor(connection, null, server);
    }

    internal bool ApplyCatalogPage(string server, CatalogCursor expected, SyncCatalogReply page)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (ReadCatalogCursor(connection, transaction, server) != expected)
        {
            return false;
        }

        if (page.ResetRequired)
        {
            using var clear = CatalogCommand(connection, transaction, server, """
                DELETE FROM cached_catalog WHERE server = $server;
                DELETE FROM pending_catalog WHERE server = $server;
                """);
            clear.ExecuteNonQuery();
        }
        else
        {
            foreach (var change in page.Changes)
            {
                ApplyCatalogChange(connection, transaction, server, change);
            }

            if (!page.HasMore)
            {
                using var publish = CatalogCommand(connection, transaction, server, """
                    DELETE FROM cached_catalog WHERE server = $server AND (kind, entity_key) IN (
                        SELECT kind, entity_key FROM pending_catalog WHERE server = $server AND removed
                    );
                    INSERT INTO cached_catalog(server, kind, entity_key, payload, name, product, price_type, vat_code,
                        effective_from, publication_order, search_name)
                    SELECT server, kind, entity_key, payload, name, product, price_type, vat_code,
                        effective_from, publication_order, search_name FROM pending_catalog WHERE server = $server AND NOT removed
                    ON CONFLICT(server, kind, entity_key) DO UPDATE SET
                        payload = excluded.payload, name = excluded.name, product = excluded.product,
                        price_type = excluded.price_type, vat_code = excluded.vat_code, effective_from = excluded.effective_from,
                        publication_order = excluded.publication_order, search_name = excluded.search_name;
                    DELETE FROM pending_catalog WHERE server = $server;
                    """);
                publish.ExecuteNonQuery();
            }
        }

        using var cursor = CatalogCommand(connection, transaction, server, """
            INSERT INTO catalog_cursor(server, epoch, revision, ready) VALUES ($server, $epoch, $revision, $ready)
            ON CONFLICT(server) DO UPDATE SET epoch = excluded.epoch, revision = excluded.revision, ready = excluded.ready;
            """);
        cursor.Parameters.AddWithValue("$epoch", page.CacheEpoch);
        cursor.Parameters.AddWithValue("$revision", page.ResetRequired ? 0 : page.NextRevision);
        cursor.Parameters.AddWithValue("$ready", !page.ResetRequired && (expected.Ready || !page.HasMore));
        cursor.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    private static void ApplyCatalogChange(SqliteConnection connection, SqliteTransaction transaction, string server,
        CatalogChange change)
    {
        var kind = change.EntityCase;
        var entry = kind switch
        {
            CatalogChange.EntityOneofCase.Product => new CatalogIndex(change.Product.Id, Name: change.Product.Name,
                Product: change.Product.Profile?.UnitId ?? ""),
            CatalogChange.EntityOneofCase.Barcode => new CatalogIndex(change.Barcode.Barcode.Value, Product: change.Barcode.ProductId),
            CatalogChange.EntityOneofCase.Unit => new CatalogIndex(change.Unit.Id),
            CatalogChange.EntityOneofCase.PriceType => new CatalogIndex(change.PriceType.Id),
            CatalogChange.EntityOneofCase.Price => new CatalogIndex(change.Price.Id, Product: change.Price.ProductId,
                PriceType: change.Price.PriceTypeId, EffectiveFrom: change.Price.EffectiveFrom, Order: change.Price.PublicationOrder),
            CatalogChange.EntityOneofCase.VatRate => new CatalogIndex(change.VatRate.Id, VatCode: change.VatRate.Code,
                EffectiveFrom: change.VatRate.EffectiveFrom),
            CatalogChange.EntityOneofCase.RemovedPriceId => new CatalogIndex(change.RemovedPriceId),
            _ => throw new InvalidDataException("Unknown catalog entry.")
        };
        var removed = kind == CatalogChange.EntityOneofCase.RemovedPriceId;
        using var write = CatalogCommand(connection, transaction, server, """
            INSERT INTO pending_catalog(server, kind, entity_key, payload, name, product, price_type, vat_code,
                effective_from, publication_order, removed, search_name)
            VALUES ($server, $kind, $key, $payload, $name, $product, $type, $code, $effective, $order, $removed, $folded)
            ON CONFLICT(server, kind, entity_key) DO UPDATE SET
                payload = excluded.payload, name = excluded.name, product = excluded.product,
                price_type = excluded.price_type, vat_code = excluded.vat_code, effective_from = excluded.effective_from,
                publication_order = excluded.publication_order, removed = excluded.removed, search_name = excluded.search_name;
            """);
        write.Parameters.AddWithValue("$kind", (int)(removed ? CatalogChange.EntityOneofCase.Price : kind));
        write.Parameters.AddWithValue("$key", entry.Key);
        write.Parameters.AddWithValue("$payload", change.ToByteArray());
        write.Parameters.AddWithValue("$name", entry.Name);
        write.Parameters.AddWithValue("$folded", entry.Name.ToUpperInvariant());
        write.Parameters.AddWithValue("$product", entry.Product);
        write.Parameters.AddWithValue("$type", entry.PriceType);
        write.Parameters.AddWithValue("$code", entry.VatCode);
        write.Parameters.AddWithValue("$effective", entry.EffectiveFrom);
        write.Parameters.AddWithValue("$order", entry.Order);
        write.Parameters.AddWithValue("$removed", removed);
        write.ExecuteNonQuery();
    }

    private static CatalogCursor ReadCatalogCursor(SqliteConnection connection, SqliteTransaction? transaction, string server)
    {
        using var query = CatalogCommand(connection, transaction, server,
            "SELECT epoch, revision, ready FROM catalog_cursor WHERE server = $server;");
        using var row = query.ExecuteReader();
        return row.Read() ? new CatalogCursor(row.GetString(0), row.GetInt64(1), row.GetBoolean(2)) : new CatalogCursor("", 0, false);
    }

    private static SqliteCommand CatalogCommand(SqliteConnection connection, SqliteTransaction? transaction, string server, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$server", server);
        return command;
    }

    private static CatalogChange ParseCatalog(SqliteDataReader row, int field) =>
        CatalogChange.Parser.ParseFrom(row.GetFieldValue<byte[]>(field));

    private sealed record CatalogIndex(string Key, string Name = "", string Product = "", string PriceType = "",
        string VatCode = "", string EffectiveFrom = "", long Order = 0);
}

internal sealed record CatalogCursor(string Epoch, long Revision, bool Ready);

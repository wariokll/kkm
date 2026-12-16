using System.Data;
using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeProductCatalogAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 4;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var migration = Command(transaction, """
            CREATE TABLE inventory_measurement_unit (
                id uuid PRIMARY KEY,
                name text NOT NULL,
                source_system text NOT NULL,
                source_id text NOT NULL,
                symbol text NOT NULL,
                quantity_decimals integer NOT NULL CHECK (quantity_decimals BETWEEN 0 AND 3),
                UNIQUE (source_system, source_id)
            );
            ALTER TABLE inventory_product
                ADD COLUMN unit_id uuid REFERENCES inventory_measurement_unit (id),
                ADD COLUMN quantity_kind integer NOT NULL DEFAULT 0 CHECK (quantity_kind BETWEEN 0 AND 2),
                ADD COLUMN requires_marking boolean NOT NULL DEFAULT false,
                ADD COLUMN alcohol_kind text NOT NULL DEFAULT '',
                ADD COLUMN alcohol_volume_ml integer NOT NULL DEFAULT 0,
                ADD COLUMN alcohol_strength integer NOT NULL DEFAULT 0,
                ADD COLUMN alcohol_kind_code text NOT NULL DEFAULT '',
                ADD CHECK ((unit_id IS NULL) = (quantity_kind = 0));

            CREATE TABLE inventory_product_barcode (
                barcode text PRIMARY KEY,
                product_id uuid NOT NULL REFERENCES inventory_product (id),
                source_system text NOT NULL,
                source_id text NOT NULL,
                UNIQUE (source_system, source_id)
            );
            CREATE INDEX inventory_product_barcode_product ON inventory_product_barcode(product_id);
            INSERT INTO inventory_product_barcode (barcode, product_id, source_system, source_id)
            SELECT barcode, id, source_system, source_id FROM inventory_product WHERE barcode IS NOT NULL;

            CREATE INDEX inventory_stock_change_product ON inventory_stock_change(product_id);
            CREATE INDEX inventory_lot_product ON inventory_lot(product_id);
            INSERT INTO inventory_schema VALUES (4);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    public Task<AddReferenceReply> AddMeasurementUnitAsync(Guid actor, ReferenceIdentity reference, string symbol,
        int quantityDecimals, CancellationToken token) => WriteAsync(async transaction =>
    {
        object[] parameters = [reference.Id, reference.Name, reference.SourceSystem, reference.SourceId, symbol, quantityDecimals];
        await using var insert = Command(transaction, """
            INSERT INTO inventory_measurement_unit (id, name, source_system, source_id, symbol, quantity_decimals)
            VALUES ($1, $2, $3, $4, $5, $6) ON CONFLICT DO NOTHING RETURNING id;
            """, parameters);
        if (await insert.ExecuteScalarAsync(token) is Guid)
        {
            await audit.AppendAsync(transaction, actor, "inventory.measurement_unit_added", reference.Id, token);
            return new AddReferenceReply { Id = reference.Id.ToString() };
        }

        await using var replay = Command(transaction, """
            SELECT 1 FROM inventory_measurement_unit
            WHERE id = $1 AND name = $2 AND source_system = $3 AND source_id = $4
                AND symbol = $5 AND quantity_decimals = $6;
            """, parameters);
        if (await replay.ExecuteScalarAsync(token) is null)
        {
            throw Failure(StatusCode.AlreadyExists, "The measurement unit ID or source key is already in use.");
        }

        return new AddReferenceReply { Id = reference.Id.ToString(), Duplicate = true };
    }, token);

    public async Task<ListMeasurementUnitsReply> ListMeasurementUnitsAsync(CancellationToken token)
    {
        await using var query = _dataSource.CreateCommand("""
            SELECT id, name, source_system, source_id, symbol, quantity_decimals
            FROM inventory_measurement_unit ORDER BY name, id;
            """);
        await using var rows = await query.ExecuteReaderAsync(token);
        var reply = new ListMeasurementUnitsReply();
        while (await rows.ReadAsync(token))
        {
            reply.Units.Add(ReadMeasurementUnit(rows, 0));
        }

        return reply;
    }

    public Task<AddReferenceReply> ConfigureProductAsync(Guid actor, Guid product, Guid unitId, ProductProfile profile,
        int? markingGroup, CancellationToken token) => WriteAsync(async transaction =>
    {
        await using var unit = Command(transaction,
            "SELECT quantity_decimals FROM inventory_measurement_unit WHERE id = $1;", unitId);
        if (await unit.ExecuteScalarAsync(token) is not int decimals)
        {
            throw Failure(StatusCode.NotFound, "The measurement unit does not exist.");
        }

        if ((profile.QuantityKind == ProductQuantityKind.Piece) != (decimals == 0))
        {
            throw Failure(StatusCode.InvalidArgument,
                "A piece product needs a whole-number unit. A weighted product needs a fractional unit.");
        }

        await using var current = Command(transaction,
            "SELECT unit_id, quantity_kind, marking_group_id FROM inventory_product WHERE id = $1;", product);
        Guid? previousUnit;
        int previousKind;
        int previousMarkingGroup;
        await using (var row = await current.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token))
            {
                throw Failure(StatusCode.NotFound, "The product does not exist.");
            }

            previousUnit = row.IsDBNull(0) ? null : row.GetGuid(0);
            previousKind = row.GetInt32(1);
            previousMarkingGroup = row.GetInt32(2);
        }

        var kind = (int)profile.QuantityKind;
        if (previousUnit is null || previousUnit != unitId || previousKind != kind)
        {
            await CheckProductHistoryAsync(transaction, product, previousUnit.HasValue, decimals, token);
        }

        var alcohol = profile.Alcohol;
        await using var update = Command(transaction, """
            UPDATE inventory_product SET
                unit_id = $2, quantity_kind = $3, requires_marking = $4, alcohol_kind = $5,
                alcohol_volume_ml = $6, alcohol_strength = $7, alcohol_kind_code = $8, marking_group_id = $9
            WHERE id = $1 AND (unit_id, quantity_kind, requires_marking, alcohol_kind,
                alcohol_volume_ml, alcohol_strength, alcohol_kind_code, marking_group_id)
                IS DISTINCT FROM ($2, $3, $4, $5, $6, $7, $8, $9);
            """, product, unitId, kind, profile.RequiresMarking, alcohol?.Kind ?? "",
            alcohol?.VolumeMilliliters ?? 0, alcohol?.StrengthHundredthsPercent ?? 0, alcohol?.ProductKindCode ?? "",
            markingGroup ?? previousMarkingGroup);
        var changed = await update.ExecuteNonQueryAsync(token) != 0;
        if (changed)
        {
            await MarkProductStockChangedAsync(transaction, product, token);
            await audit.AppendAsync(transaction, actor, "inventory.product_configured", product, token);
        }

        return new AddReferenceReply { Id = product.ToString(), Duplicate = !changed };
    }, token);

    public Task<AddReferenceReply> AddProductBarcodeAsync(Guid actor, Guid product, string barcode, string system,
        string source, CancellationToken token) => WriteAsync(async transaction =>
    {
        await CheckReferenceExistsAsync(transaction, "inventory_product", product, token);
        var added = await InsertProductBarcodeAsync(transaction, product, barcode, system, source, token);
        if (added)
        {
            await MarkProductStockChangedAsync(transaction, product, token);
            await audit.AppendAsync(transaction, actor, "inventory.product_barcode_added", product, token);
        }

        return new AddReferenceReply { Id = product.ToString(), Duplicate = !added };
    }, token);

    public async Task<ProductDetails> ReadProductAsync(Guid? product, string barcode, CancellationToken token)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var lookup = product.HasValue ? "$1" : "(SELECT product_id FROM inventory_product_barcode WHERE barcode = $1)";
        await using var query = Command(transaction, $"""
            SELECT p.id, p.name, p.source_system, p.source_id, COALESCE(p.barcode, ''),
                p.quantity_kind, p.requires_marking, p.alcohol_kind, p.alcohol_volume_ml, p.alcohol_strength, p.alcohol_kind_code,
                unit.id, unit.name, unit.source_system, unit.source_id, unit.symbol, unit.quantity_decimals,
                p.requires_egais_mark, p.egais_alcohol, p.marking_group_id
            FROM inventory_product AS p LEFT JOIN inventory_measurement_unit AS unit ON unit.id = p.unit_id
            WHERE p.id = {lookup};
            """, (object?)product ?? barcode);
        Guid id;
        ProductDetails result;
        await using (var row = await query.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token))
            {
                throw Failure(StatusCode.NotFound, "The product does not exist.");
            }

            id = row.GetGuid(0);
            result = new ProductDetails
            {
                Id = id.ToString(), Name = row.GetString(1), SourceSystem = row.GetString(2),
                SourceId = row.GetString(3), PrimaryBarcode = row.GetString(4), RequiresEgaisMark = row.GetBoolean(17),
                EgaisAlcohol = row.GetBoolean(18), MarkingGroupId = row.GetInt32(19)
            };
            if (!row.IsDBNull(11))
            {
                result.Unit = ReadMeasurementUnit(row, 11);
                result.Profile = new ProductProfile
                {
                    UnitId = result.Unit.Id, QuantityKind = (ProductQuantityKind)row.GetInt32(5),
                    RequiresMarking = row.GetBoolean(6)
                };
                var alcoholKind = row.GetString(7);
                if (alcoholKind.Length != 0)
                {
                    result.Profile.Alcohol = new AlcoholDetails
                    {
                        Kind = alcoholKind, VolumeMilliliters = row.GetInt32(8), StrengthHundredthsPercent = row.GetInt32(9),
                        ProductKindCode = row.GetString(10)
                    };
                }
            }
        }

        await using var barcodes = Command(transaction, """
            SELECT barcode, source_system, source_id FROM inventory_product_barcode WHERE product_id = $1 ORDER BY barcode;
            """, id);
        await using var codes = await barcodes.ExecuteReaderAsync(token);
        while (await codes.ReadAsync(token))
        {
            result.Barcodes.Add(new ProductBarcode
            {
                Value = codes.GetString(0), SourceSystem = codes.GetString(1), SourceId = codes.GetString(2)
            });
        }

        return result;
    }

    private static MeasurementUnit ReadMeasurementUnit(NpgsqlDataReader row, int offset) => new()
    {
        Id = row.GetGuid(offset).ToString(), Name = row.GetString(offset + 1), SourceSystem = row.GetString(offset + 2),
        SourceId = row.GetString(offset + 3), Symbol = row.GetString(offset + 4), QuantityDecimals = row.GetInt32(offset + 5)
    };

    private static async Task CheckProductHistoryAsync(NpgsqlTransaction transaction, Guid product, bool configured,
        int decimals, CancellationToken token)
    {
        // A legacy product can receive its first unit if it describes every previously posted quantity.
        await using var history = Command(transaction, """
            SELECT 1 FROM inventory_lot AS l JOIN inventory_movement AS m ON m.lot_id = l.id
            WHERE l.product_id = $1 AND ($2 OR m.quantity_milli % $3 <> 0) LIMIT 1;
            """, product, configured, QuantityStep(decimals));
        if (await history.ExecuteScalarAsync(token) is not null)
        {
            throw Failure(StatusCode.FailedPrecondition, "The measurement unit conflicts with posted product movements.");
        }
    }

    private static int QuantityStep(int decimals) => decimals switch
    {
        0 => 1000, 1 => 100, 2 => 10, 3 => 1,
        _ => throw new ArgumentOutOfRangeException(nameof(decimals))
    };

    private static async Task<bool> InsertProductBarcodeAsync(NpgsqlTransaction transaction, Guid product, string barcode,
        string system, string source, CancellationToken token)
    {
        await using var insert = Command(transaction, """
            INSERT INTO inventory_product_barcode (barcode, product_id, source_system, source_id)
            VALUES ($1, $2, $3, $4) ON CONFLICT DO NOTHING RETURNING barcode;
            """, barcode, product, system, source);
        if (await insert.ExecuteScalarAsync(token) is string)
        {
            return true;
        }

        await using var replay = Command(transaction, """
            SELECT 1 FROM inventory_product_barcode
            WHERE barcode = $1 AND product_id = $2 AND source_system = $3 AND source_id = $4;
            """, barcode, product, system, source);
        if (await replay.ExecuteScalarAsync(token) is null)
        {
            throw Failure(StatusCode.AlreadyExists, "The barcode or source key is already in use.");
        }

        return false;
    }

    private static async Task MarkProductStockChangedAsync(NpgsqlTransaction transaction, Guid product, CancellationToken token)
    {
        await using var mark = Command(transaction,
            "UPDATE inventory_stock_change SET revision = DEFAULT WHERE product_id = $1;", product);
        await mark.ExecuteNonQueryAsync(token);
    }
}

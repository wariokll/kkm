using Grpc.Core;
using Npgsql;
using Retail.Inventory.V1;

namespace Retail.Inventory;

internal sealed partial class PostgresInventory
{
    private static async Task InitializeOrganizationDirectoryAsync(NpgsqlTransaction transaction)
    {
        await using var check = Command(transaction, "SELECT 1 FROM inventory_schema WHERE version = 3;");
        if (await check.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var migration = Command(transaction, """
            CREATE TABLE inventory_organization (
                id uuid PRIMARY KEY,
                name text NOT NULL,
                source_system text NOT NULL,
                source_id text NOT NULL,
                UNIQUE (source_system, source_id)
            );
            CREATE TABLE inventory_store (
                id uuid PRIMARY KEY,
                name text NOT NULL,
                source_system text NOT NULL,
                source_id text NOT NULL,
                organization_id uuid NOT NULL REFERENCES inventory_organization (id),
                UNIQUE (source_system, source_id)
            );
            CREATE INDEX inventory_store_organization ON inventory_store (organization_id, name, id);

            ALTER TABLE inventory_warehouse ADD COLUMN store_id uuid REFERENCES inventory_store (id);
            CREATE INDEX inventory_warehouse_store ON inventory_warehouse (store_id, name, id);
            INSERT INTO inventory_schema VALUES (3);
            """);
        await migration.ExecuteNonQueryAsync();
    }

    public Task<AddReferenceReply> AddReferenceAsync(Guid actor, ReferenceKind kind, ReferenceIdentity reference,
        Guid? parent, string barcode, CancellationToken token) => WriteAsync(async transaction =>
    {
        if (parent is { } parentId)
        {
            var parentTable = kind == ReferenceKind.Store ? "inventory_organization" : "inventory_store";
            await CheckReferenceExistsAsync(transaction, parentTable, parentId, token);
        }

        // The SQL identifiers and fragments come from the reference kind, not from request text.
        var (table, action, column, value, compare) = kind switch
        {
            ReferenceKind.Organization => ("inventory_organization", "inventory.organization_added", "", "", ""),
            ReferenceKind.Store => ("inventory_store", "inventory.store_added",
                ", organization_id", ", $5", " AND organization_id = $5"),
            ReferenceKind.Warehouse when parent.HasValue => ("inventory_warehouse", "inventory.warehouse_added",
                ", store_id", ", $5", " AND store_id = $5"),
            ReferenceKind.Warehouse => ("inventory_warehouse", "inventory.warehouse_added", "", "", ""),
            ReferenceKind.Product => ("inventory_product", "inventory.product_added",
                ", barcode", ", NULLIF($5, '')", " AND barcode IS NOT DISTINCT FROM NULLIF($5, '')"),
            ReferenceKind.PriceType => ("inventory_price_type", "inventory.price_type_added", "", "", ""),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        object[] parameters = [reference.Id, reference.Name, reference.SourceSystem, reference.SourceId];
        if (parent is { } related)
        {
            parameters = [.. parameters, related];
        }
        else if (kind == ReferenceKind.Product)
        {
            parameters = [.. parameters, barcode];
        }

        await using var insert = Command(transaction, $"""
            INSERT INTO {table} (id, name, source_system, source_id{column})
            VALUES ($1, $2, $3, $4{value}) ON CONFLICT DO NOTHING RETURNING id;
            """, parameters);
        if (await insert.ExecuteScalarAsync(token) is Guid)
        {
            if (kind == ReferenceKind.Product && barcode.Length != 0)
            {
                await InsertProductBarcodeAsync(transaction, reference.Id, barcode, reference.SourceSystem,
                    reference.SourceId, token);
            }

            await audit.AppendAsync(transaction, actor, action, reference.Id, token);
            return new AddReferenceReply { Id = reference.Id.ToString() };
        }

        await using var replay = Command(transaction, $"""
            SELECT 1 FROM {table} WHERE id = $1 AND name = $2 AND source_system = $3 AND source_id = $4{compare};
            """, parameters);
        if (await replay.ExecuteScalarAsync(token) is null)
        {
            throw Failure(StatusCode.AlreadyExists, "The reference ID, source key or barcode is already in use.");
        }

        return new AddReferenceReply { Id = reference.Id.ToString(), Duplicate = true };
    }, token);

    public Task<AddReferenceReply> AssignWarehouseStoreAsync(Guid actor, Guid warehouse, Guid store, CancellationToken token) =>
        WriteAsync(async transaction =>
        {
            await CheckReferenceExistsAsync(transaction, "inventory_store", store, token);
            await using var lookup = Command(transaction, "SELECT store_id FROM inventory_warehouse WHERE id = $1;", warehouse);
            var assignment = await lookup.ExecuteScalarAsync(token);
            if (assignment is null)
            {
                throw Failure(StatusCode.NotFound, "The warehouse does not exist.");
            }

            if (assignment is Guid existing)
            {
                if (existing != store)
                {
                    throw Failure(StatusCode.FailedPrecondition, "The warehouse is already assigned to another store.");
                }

                return new AddReferenceReply { Id = warehouse.ToString(), Duplicate = true };
            }

            await using var update = Command(transaction,
                "UPDATE inventory_warehouse SET store_id = $2 WHERE id = $1;", warehouse, store);
            await update.ExecuteNonQueryAsync(token);
            await audit.AppendAsync(transaction, actor, "inventory.warehouse_assigned", warehouse, token);
            return new AddReferenceReply { Id = warehouse.ToString() };
        }, token);

    public async Task<ListOrganizationsReply> ListOrganizationsAsync(CancellationToken token)
    {
        await using var query = _dataSource.CreateCommand(
            "SELECT id, name, source_system, source_id FROM inventory_organization ORDER BY name, id;");
        await using var rows = await query.ExecuteReaderAsync(token);
        var reply = new ListOrganizationsReply();
        while (await rows.ReadAsync(token))
        {
            reply.Organizations.Add(new Organization
            {
                Id = rows.GetGuid(0).ToString(), Name = rows.GetString(1),
                SourceSystem = rows.GetString(2), SourceId = rows.GetString(3)
            });
        }

        return reply;
    }

    public async Task<ListStoresReply> ListStoresAsync(Guid? organization, CancellationToken token)
    {
        await using var query = _dataSource.CreateCommand("""
            SELECT id, name, source_system, source_id, organization_id FROM inventory_store
            WHERE NULLIF($1, '') IS NULL OR organization_id = NULLIF($1, '')::uuid
            ORDER BY name, id;
            """);
        query.Parameters.Add(new NpgsqlParameter { Value = organization?.ToString() ?? "" });
        await using var rows = await query.ExecuteReaderAsync(token);
        var reply = new ListStoresReply();
        while (await rows.ReadAsync(token))
        {
            reply.Stores.Add(new Store
            {
                Id = rows.GetGuid(0).ToString(), Name = rows.GetString(1),
                SourceSystem = rows.GetString(2), SourceId = rows.GetString(3),
                OrganizationId = rows.GetGuid(4).ToString()
            });
        }

        return reply;
    }

    public async Task<ListWarehousesReply> ListWarehousesAsync(Guid? store, CancellationToken token)
    {
        await using var query = _dataSource.CreateCommand("""
            SELECT id, name, source_system, source_id, store_id FROM inventory_warehouse
            WHERE NULLIF($1, '') IS NULL OR store_id = NULLIF($1, '')::uuid
            ORDER BY name, id;
            """);
        query.Parameters.Add(new NpgsqlParameter { Value = store?.ToString() ?? "" });
        await using var rows = await query.ExecuteReaderAsync(token);
        var reply = new ListWarehousesReply();
        while (await rows.ReadAsync(token))
        {
            reply.Warehouses.Add(new Warehouse
            {
                Id = rows.GetGuid(0).ToString(), Name = rows.GetString(1),
                SourceSystem = rows.GetString(2), SourceId = rows.GetString(3),
                StoreId = rows.IsDBNull(4) ? "" : rows.GetGuid(4).ToString()
            });
        }

        return reply;
    }

    private static async Task CheckReferenceExistsAsync(NpgsqlTransaction transaction, string table, Guid id,
        CancellationToken token)
    {
        await using var lookup = Command(transaction, $"SELECT 1 FROM {table} WHERE id = $1;", id);
        if (await lookup.ExecuteScalarAsync(token) is null)
        {
            throw Failure(StatusCode.NotFound, "The parent reference does not exist.");
        }
    }
}

internal sealed record ReferenceIdentity(Guid Id, string Name, string SourceSystem, string SourceId);

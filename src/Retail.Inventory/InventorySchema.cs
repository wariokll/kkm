using Npgsql;

namespace Retail.Inventory;

public static class InventorySchema
{
    // The highest migration implemented by PostgresInventory.InitializeAsync.
    public const int CurrentVersion = 37;

    public static async Task CheckStartupAsync(NpgsqlDataSource dataSource)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        // Wait for in-flight inventory migrations before inspecting the version ledger.
        await using var gate = PostgresInventory.Command(transaction, PostgresInventory.LockWrites);
        await gate.ExecuteNonQueryAsync();
        await CheckSupportedAsync(transaction);
        await transaction.CommitAsync();
    }

    internal static async Task CheckSupportedAsync(NpgsqlTransaction transaction)
    {
        // Resolve the same relation as the migrations, without creating it on a fresh database.
        await using var exists = PostgresInventory.Command(transaction, "SELECT to_regclass('inventory_schema') IS NOT NULL;");
        if (await exists.ExecuteScalarAsync() is false) return;
        await using var version = PostgresInventory.Command(transaction, "SELECT max(version)::bigint FROM inventory_schema;");
        if (await version.ExecuteScalarAsync() is long actual && actual > CurrentVersion)
            throw new InvalidOperationException($"Inventory schema {actual} is newer than supported version {CurrentVersion}.");
    }
}

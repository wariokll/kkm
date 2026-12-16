using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Retail.Register;

public sealed record FiscalReturnTotals(long Count, decimal TotalKopecks, decimal VatKopecks);

public sealed partial class CashFiscalEmulator
{
    private static void InitializeFiscalReturns(SqliteTransaction transaction)
    {
        using var version = Command(transaction, "PRAGMA user_version;");
        if ((long)version.ExecuteScalar()! >= 3)
        {
            return;
        }

        using var migration = Command(transaction, """
            ALTER TABLE fiscal_emulator_sale ADD COLUMN return_of TEXT REFERENCES fiscal_emulator_sale(receipt_id);
            CREATE INDEX fiscal_emulator_return_of ON fiscal_emulator_sale(return_of) WHERE return_of IS NOT NULL;
            PRAGMA user_version = 3;
            """);
        migration.ExecuteNonQuery();
    }

    private static void CheckFiscalReturn(SqliteTransaction transaction, FiscalShift shift, CashReceipt receipt, Guid originalId)
    {
        using var lookup = Command(transaction, """
            SELECT payload FROM fiscal_emulator_sale WHERE receipt_id = $id AND return_of IS NULL;
            """, ("$id", originalId.ToString()));
        var original = lookup.ExecuteScalar() is byte[] data ? JsonSerializer.Deserialize<CashReceipt>(data) : null;
        if (original is null || original.RegisterId != receipt.RegisterId || original.Origin != receipt.Origin
            || original.CatalogEpoch != receipt.CatalogEpoch || original.WarehouseId != receipt.WarehouseId
            || original.PriceTypeId != receipt.PriceTypeId)
        {
            throw new CashReturnException(CashReturnError.OriginalUnavailable);
        }
        if (receipt.OriginalTerminalOperationId != original.TerminalOperationId
            || receipt.TerminalOperationId.HasValue != original.TerminalOperationId.HasValue
            || receipt.TerminalOperationId is { } refund && refund != receipt.Id)
        {
            throw new CashReturnException(CashReturnError.Conflict);
        }

        using var returns = Command(transaction, """
            SELECT payload FROM fiscal_emulator_sale WHERE return_of = $id;
            """, ("$id", originalId.ToString()));
        var previous = new List<CashReceipt>();
        using (var rows = returns.ExecuteReader())
        {
            while (rows.Read())
            {
                previous.Add(JsonSerializer.Deserialize<CashReceipt>(rows.GetFieldValue<byte[]>(0))!);
            }
        }

        CashReturnPricing.ValidateFiscalReturn(original, previous, receipt);
        var sales = ReadShiftSales(transaction, shift.Id);
        if (receipt.CashTotalKopecks > ReadCashTotals(transaction, shift, sales.CashNet).BalanceKopecks)
        {
            throw new FiscalShiftException(FiscalShiftError.InsufficientDrawerCash);
        }
    }
}

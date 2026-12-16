using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Retail.Register;

public sealed record FiscalOperator(Guid Id, string Login);

public sealed record FiscalShift(Guid Id, Guid DeviceId, long Number, DateTimeOffset OpenedAt, FiscalOperator OpenedBy,
    decimal OpeningCashKopecks = 0);

public sealed record FiscalShiftReport(FiscalShift Shift, DateTimeOffset GeneratedAt, FiscalOperator Operator,
    long SaleCount, decimal TotalKopecks, decimal VatKopecks, bool IsClosing, FiscalCashTotals? Cash = null,
    FiscalReturnTotals? Returns = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] decimal BonusPaidKopecks = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] decimal BonusReturnedKopecks = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] decimal CardPaidKopecks = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] decimal CardReturnedKopecks = 0)
{
    [JsonIgnore]
    public FiscalCashTotals Drawer => Cash ?? new FiscalCashTotals(0, 0, 0, TotalKopecks);
}

public enum FiscalShiftError
{
    NoOpenShift,
    AlreadyOpen,
    DifferentShift,
    PendingReceipts,
    OperationConflict,
    NoClosedShift,
    InvalidCashMovement,
    InsufficientDrawerCash
}

public sealed class FiscalShiftException(FiscalShiftError error) : Exception(error.ToString())
{
    public FiscalShiftError Error { get; } = error;
}

public interface IFiscalShiftDevice : ICashFiscalDevice
{
    Task<FiscalDeviceStatus> ReadStatusAsync(CancellationToken token);
    Task<FiscalShift?> GetOpenShiftAsync(CancellationToken token);
    Task<FiscalShift?> GetOpenShiftForPaymentAsync(CancellationToken token) => GetOpenShiftAsync(token);
    Task<FiscalShift> OpenShiftAsync(Guid operationId, FiscalOperator actor, CancellationToken token);
    Task<FiscalShiftReport> ReadXReportAsync(Guid shiftId, FiscalOperator actor, CancellationToken token);
    async Task<decimal> ReadDrawerBalanceAsync(Guid shiftId, FiscalOperator actor, CancellationToken token) =>
        (await ReadXReportAsync(shiftId, actor, token).ConfigureAwait(false)).Drawer.BalanceKopecks;
    Task<FiscalShiftReport> CloseShiftAsync(Guid shiftId, FiscalOperator actor, CancellationToken token);
    Task<FiscalShiftReport> ReadLastZReportAsync(CancellationToken token);
    Task<FiscalCashMovement> MoveCashAsync(Guid operationId, Guid shiftId, FiscalOperator actor, FiscalCashMovementKind kind,
        long amountKopecks, CancellationToken token);
    Task<FiscalCashMovement?> ReadLastCashMovementAsync(CancellationToken token);
}

public sealed partial class CashFiscalEmulator
{
    public Task<FiscalShift?> GetOpenShiftAsync(CancellationToken token) =>
        Task.Run(() => RunOperation(ReadOpenShift, token), token);

    public Task<FiscalShift> OpenShiftAsync(Guid operationId, FiscalOperator actor, CancellationToken token) =>
        Task.Run(() => RunOperation((transaction, deviceId) => OpenShift(transaction, deviceId, operationId, actor), token), token);

    public Task<FiscalShiftReport> ReadXReportAsync(Guid shiftId, FiscalOperator actor, CancellationToken token) =>
        Task.Run(() => RunOperation((transaction, deviceId) =>
        {
            var shift = ReadOpenShift(transaction, deviceId) ?? throw new FiscalShiftException(FiscalShiftError.NoOpenShift);
            if (shift.Id != shiftId)
            {
                throw new FiscalShiftException(FiscalShiftError.DifferentShift);
            }

            return BuildReport(transaction, shift, actor, isClosing: false);
        }, token), token);

    public Task<FiscalShiftReport> CloseShiftAsync(Guid shiftId, FiscalOperator actor, CancellationToken token) =>
        Task.Run(() => RunOperation((transaction, deviceId) => CloseShift(transaction, deviceId, shiftId, actor), token), token);

    public Task<FiscalShiftReport> ReadLastZReportAsync(CancellationToken token) =>
        Task.Run(() => RunOperation((transaction, _) =>
        {
            using var query = Command(transaction, """
                SELECT z_report FROM fiscal_emulator_shift WHERE z_report IS NOT NULL ORDER BY number DESC LIMIT 1;
                """);
            return ReadZReport(query) ?? throw new FiscalShiftException(FiscalShiftError.NoClosedShift);
        }, token), token);

    private static void InitializeShifts(SqliteTransaction transaction)
    {
        using var version = Command(transaction, "PRAGMA user_version;");
        var current = (long)version.ExecuteScalar()!;
        if (current == 0)
        {
            using var migration = Command(transaction, """
                CREATE TABLE fiscal_emulator_shift (
                    number INTEGER PRIMARY KEY,
                    id TEXT NOT NULL UNIQUE,
                    opened_at TEXT NOT NULL,
                    opened_by TEXT NOT NULL,
                    opener_login TEXT NOT NULL,
                    z_report BLOB
                );
                CREATE UNIQUE INDEX fiscal_emulator_single_open_shift
                    ON fiscal_emulator_shift((1)) WHERE z_report IS NULL;
                ALTER TABLE fiscal_emulator_sale ADD COLUMN shift_id TEXT REFERENCES fiscal_emulator_shift(id);
                ALTER TABLE fiscal_emulator_sale ADD COLUMN total_kopecks INTEGER;
                ALTER TABLE fiscal_emulator_sale ADD COLUMN vat_kopecks INTEGER;
                CREATE INDEX fiscal_emulator_sale_shift ON fiscal_emulator_sale(shift_id);
                PRAGMA user_version = 1;
                """);
            migration.ExecuteNonQuery();
        }

        if (current < 2)
        {
            InitializeCashMovements(transaction);
        }
    }

    private FiscalShift OpenShift(SqliteTransaction transaction, Guid deviceId, Guid id, FiscalOperator actor)
    {
        using var lookup = Command(transaction, """
            SELECT id, number, opened_at, opened_by, opener_login, opening_cash_kopecks
            FROM fiscal_emulator_shift WHERE id = $id;
            """, ("$id", id.ToString()));
        if (ReadShift(lookup, deviceId) is { } existing)
        {
            return existing.OpenedBy == actor ? existing : throw new FiscalShiftException(FiscalShiftError.OperationConflict);
        }

        if (ReadOpenShift(transaction, deviceId) is not null)
        {
            throw new FiscalShiftException(FiscalShiftError.AlreadyOpen);
        }

        using var previous = Command(transaction, """
            SELECT z_report FROM fiscal_emulator_shift WHERE z_report IS NOT NULL ORDER BY number DESC LIMIT 1;
            """);
        var openingCash = ReadZReport(previous)?.Drawer.BalanceKopecks ?? 0;
        var now = _clock.GetUtcNow();
        using var open = Command(transaction, """
            INSERT INTO fiscal_emulator_shift(id, opened_at, opened_by, opener_login, opening_cash_kopecks)
            VALUES ($id, $now, $actor, $login, $cash) RETURNING number;
            """, ("$id", id.ToString()), ("$now", FormatFiscalTime(now)), ("$actor", actor.Id.ToString()), ("$login", actor.Login),
            ("$cash", FormatKopecks(openingCash)));
        return new FiscalShift(id, deviceId, (long)open.ExecuteScalar()!, now, actor, openingCash);
    }

    private FiscalShiftReport CloseShift(SqliteTransaction transaction, Guid deviceId, Guid shiftId, FiscalOperator actor)
    {
        using var saved = Command(transaction, "SELECT z_report FROM fiscal_emulator_shift WHERE id = $shift;", ("$shift", shiftId.ToString()));
        if (ReadZReport(saved) is { } existing)
        {
            return existing;
        }

        var shift = ReadOpenShift(transaction, deviceId) ?? throw new FiscalShiftException(FiscalShiftError.NoOpenShift);
        if (shift.Id != shiftId)
        {
            throw new FiscalShiftException(FiscalShiftError.DifferentShift);
        }

        var report = BuildReport(transaction, shift, actor, isClosing: true);
        using var close = Command(transaction, "UPDATE fiscal_emulator_shift SET z_report = $report WHERE id = $shift;",
            ("$report", JsonSerializer.SerializeToUtf8Bytes(report)), ("$shift", shiftId.ToString()));
        close.ExecuteNonQuery();
        return report;
    }

    private FiscalShiftReport BuildReport(SqliteTransaction transaction, FiscalShift shift, FiscalOperator actor, bool isClosing)
    {
        var sales = ReadShiftSales(transaction, shift.Id);
        return new FiscalShiftReport(shift, _clock.GetUtcNow(), actor, sales.Count, sales.Total, sales.Vat, isClosing,
            ReadCashTotals(transaction, shift, sales.CashNet), sales.Refunds, sales.BonusPaid, sales.BonusReturned,
            sales.CardPaid, sales.CardReturned);
    }

    private static void InitializeFiscalBonusPayments(SqliteTransaction transaction)
    {
        using var version = Command(transaction, "PRAGMA user_version;");
        if ((long)version.ExecuteScalar()! >= 4)
        {
            return;
        }

        using var schema = Command(transaction, """
            ALTER TABLE fiscal_emulator_sale ADD COLUMN bonus_payment_kopecks INTEGER NOT NULL DEFAULT 0;
            PRAGMA user_version = 4;
            """);
        schema.ExecuteNonQuery();
    }

    private static void InitializeFiscalCardPayments(SqliteTransaction transaction)
    {
        using var version = Command(transaction, "PRAGMA user_version;");
        if ((long)version.ExecuteScalar()! >= 5)
        {
            return;
        }

        using var schema = Command(transaction, """
            ALTER TABLE fiscal_emulator_sale ADD COLUMN card_payment_kopecks INTEGER NOT NULL DEFAULT 0;
            PRAGMA user_version = 5;
            """);
        schema.ExecuteNonQuery();
    }

    private readonly record struct ShiftSales(long Count, decimal Total, decimal Vat, FiscalReturnTotals Refunds,
        decimal BonusPaid, decimal BonusReturned, decimal CardPaid, decimal CardReturned)
    {
        public decimal CashNet => Total - BonusPaid - CardPaid - (Refunds.TotalKopecks - BonusReturned - CardReturned);
    }

    private static ShiftSales ReadShiftSales(SqliteTransaction transaction, Guid shiftId)
    {
        using var sales = Command(transaction, """
            SELECT total_kopecks, vat_kopecks, return_of IS NOT NULL, bonus_payment_kopecks, card_payment_kopecks
            FROM fiscal_emulator_sale WHERE shift_id = $shift;
            """, ("$shift", shiftId.ToString()));
        using var rows = sales.ExecuteReader();
        long count = 0;
        decimal total = 0;
        decimal vat = 0;
        long refundCount = 0;
        decimal refunded = 0;
        decimal refundedVat = 0;
        decimal bonusPaid = 0;
        decimal bonusReturned = 0;
        decimal cardPaid = 0;
        decimal cardReturned = 0;
        while (rows.Read())
        {
            if (rows.GetBoolean(2))
            {
                refundCount++;
                refunded += rows.GetInt64(0);
                refundedVat += rows.GetInt64(1);
                bonusReturned += rows.GetInt64(3);
                cardReturned += rows.GetInt64(4);
            }
            else
            {
                count++;
                total += rows.GetInt64(0);
                vat += rows.GetInt64(1);
                bonusPaid += rows.GetInt64(3);
                cardPaid += rows.GetInt64(4);
            }
        }

        return new ShiftSales(count, total, vat, new FiscalReturnTotals(refundCount, refunded, refundedVat), bonusPaid, bonusReturned,
            cardPaid, cardReturned);
    }

    private static FiscalShift? ReadOpenShift(SqliteTransaction transaction, Guid deviceId)
    {
        using var query = Command(transaction, """
            SELECT id, number, opened_at, opened_by, opener_login, opening_cash_kopecks
            FROM fiscal_emulator_shift WHERE z_report IS NULL;
            """);
        return ReadShift(query, deviceId);
    }

    private static FiscalShift? ReadShift(SqliteCommand query, Guid deviceId)
    {
        using var row = query.ExecuteReader();
        return row.Read() ? new FiscalShift(Guid.Parse(row.GetString(0)), deviceId, row.GetInt64(1), ReadFiscalTime(row, 2),
            new FiscalOperator(Guid.Parse(row.GetString(3)), row.GetString(4)), ReadKopecks(row, 5)) : null;
    }

    private static FiscalShiftReport? ReadZReport(SqliteCommand query) =>
        query.ExecuteScalar() is byte[] data ? JsonSerializer.Deserialize<FiscalShiftReport>(data) : null;
}

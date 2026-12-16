using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Retail.Register;

public enum FiscalCashMovementKind
{
    Deposit = 1,
    Withdrawal = 2
}

public sealed record FiscalCashTotals(decimal OpeningKopecks, decimal DepositedKopecks, decimal WithdrawnKopecks, decimal BalanceKopecks);

public sealed record FiscalCashMovement(Guid OperationId, Guid ShiftId, FiscalCashMovementKind Kind, long AmountKopecks,
    FiscalOperator Operator, DateTimeOffset RecordedAt, decimal BalanceKopecks);

public sealed partial class CashFiscalEmulator
{
    public Task<FiscalCashMovement> MoveCashAsync(Guid operationId, Guid shiftId, FiscalOperator actor, FiscalCashMovementKind kind,
        long amountKopecks, CancellationToken token) =>
        Task.Run(() => RunOperation((transaction, deviceId) =>
            MoveCash(transaction, deviceId, operationId, shiftId, actor, kind, amountKopecks), token), token);

    public Task<FiscalCashMovement?> ReadLastCashMovementAsync(CancellationToken token) =>
        Task.Run(() => RunOperation((transaction, _) =>
        {
            using var query = Command(transaction, """
                SELECT operation_id, shift_id, kind, amount_kopecks, actor_id, actor_login, recorded_at, balance_kopecks
                FROM fiscal_emulator_cash_movement ORDER BY sequence DESC LIMIT 1;
                """);
            return ReadCashMovement(query);
        }, token), token);

    private static void InitializeCashMovements(SqliteTransaction transaction)
    {
        using var migration = Command(transaction, """
            ALTER TABLE fiscal_emulator_shift ADD COLUMN opening_cash_kopecks TEXT NOT NULL DEFAULT '0';
            CREATE TABLE fiscal_emulator_cash_movement (
                sequence INTEGER PRIMARY KEY,
                operation_id TEXT NOT NULL UNIQUE,
                shift_id TEXT NOT NULL REFERENCES fiscal_emulator_shift(id),
                kind INTEGER NOT NULL CHECK (kind IN (1, 2)),
                amount_kopecks INTEGER NOT NULL CHECK (amount_kopecks > 0),
                actor_id TEXT NOT NULL,
                actor_login TEXT NOT NULL,
                recorded_at TEXT NOT NULL,
                balance_kopecks TEXT NOT NULL
            );
            CREATE INDEX fiscal_emulator_cash_shift ON fiscal_emulator_cash_movement(shift_id);
            PRAGMA user_version = 2;
            """);
        migration.ExecuteNonQuery();
    }

    private FiscalCashMovement MoveCash(SqliteTransaction transaction, Guid deviceId, Guid operationId, Guid shiftId,
        FiscalOperator actor, FiscalCashMovementKind kind, long amountKopecks)
    {
        if (operationId == Guid.Empty || actor.Id == Guid.Empty || string.IsNullOrWhiteSpace(actor.Login)
            || amountKopecks <= 0 || kind is not (FiscalCashMovementKind.Deposit or FiscalCashMovementKind.Withdrawal))
        {
            throw new FiscalShiftException(FiscalShiftError.InvalidCashMovement);
        }

        using var lookup = Command(transaction, """
            SELECT operation_id, shift_id, kind, amount_kopecks, actor_id, actor_login, recorded_at, balance_kopecks
            FROM fiscal_emulator_cash_movement WHERE operation_id = $id;
            """, ("$id", operationId.ToString()));
        if (ReadCashMovement(lookup) is { } existing)
        {
            return existing.ShiftId == shiftId && existing.Kind == kind && existing.AmountKopecks == amountKopecks && existing.Operator == actor
                ? existing : throw new FiscalShiftException(FiscalShiftError.OperationConflict);
        }

        var shift = ReadOpenShift(transaction, deviceId) ?? throw new FiscalShiftException(FiscalShiftError.NoOpenShift);
        if (shift.Id != shiftId)
        {
            throw new FiscalShiftException(FiscalShiftError.DifferentShift);
        }

        var sales = ReadShiftSales(transaction, shift.Id);
        var cash = ReadCashTotals(transaction, shift, sales.CashNet);
        var balance = cash.BalanceKopecks + (kind == FiscalCashMovementKind.Deposit ? amountKopecks : -amountKopecks);
        if (balance < 0)
        {
            throw new FiscalShiftException(FiscalShiftError.InsufficientDrawerCash);
        }

        var now = _clock.GetUtcNow();
        using var save = Command(transaction, """
            INSERT INTO fiscal_emulator_cash_movement(
                operation_id, shift_id, kind, amount_kopecks, actor_id, actor_login, recorded_at, balance_kopecks)
            VALUES ($id, $shift, $kind, $amount, $actor, $login, $now, $balance);
            """, ("$id", operationId.ToString()), ("$shift", shiftId.ToString()), ("$kind", (int)kind),
            ("$amount", amountKopecks), ("$actor", actor.Id.ToString()), ("$login", actor.Login),
            ("$now", FormatFiscalTime(now)), ("$balance", FormatKopecks(balance)));
        save.ExecuteNonQuery();
        return new FiscalCashMovement(operationId, shiftId, kind, amountKopecks, actor, now, balance);
    }

    private static FiscalCashTotals ReadCashTotals(SqliteTransaction transaction, FiscalShift shift, decimal cashSales)
    {
        using var query = Command(transaction, """
            SELECT kind, amount_kopecks FROM fiscal_emulator_cash_movement WHERE shift_id = $shift;
            """, ("$shift", shift.Id.ToString()));
        using var rows = query.ExecuteReader();
        decimal deposited = 0;
        decimal withdrawn = 0;
        while (rows.Read())
        {
            var amount = rows.GetInt64(1);
            if (rows.GetInt32(0) == (int)FiscalCashMovementKind.Deposit)
            {
                deposited += amount;
            }
            else
            {
                withdrawn += amount;
            }
        }

        return new FiscalCashTotals(shift.OpeningCashKopecks, deposited, withdrawn,
            shift.OpeningCashKopecks + cashSales + deposited - withdrawn);
    }

    private static FiscalCashMovement? ReadCashMovement(SqliteCommand query)
    {
        using var row = query.ExecuteReader();
        return row.Read() ? new FiscalCashMovement(Guid.Parse(row.GetString(0)), Guid.Parse(row.GetString(1)),
            (FiscalCashMovementKind)row.GetInt32(2), row.GetInt64(3), new FiscalOperator(Guid.Parse(row.GetString(4)), row.GetString(5)),
            ReadFiscalTime(row, 6), ReadKopecks(row, 7)) : null;
    }

    private static decimal ReadKopecks(SqliteDataReader row, int field) =>
        decimal.Parse(row.GetString(field), CultureInfo.InvariantCulture);

    private static string FormatKopecks(decimal value) => value.ToString(CultureInfo.InvariantCulture);
}

using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Retail.Register;

public enum FiscalLimitState
{
    Normal,
    Approaching,
    Reached
}

public sealed record FiscalShiftStatus(FiscalShift Shift, DateTimeOffset ClosesBy, FiscalLimitState Duration);

public sealed record FiscalStorageStatus(DateTimeOffset ExpiresAt, long DocumentsRemaining,
    FiscalLimitState Validity, FiscalLimitState Capacity, bool HasExpiration = true, bool HasDocumentsRemaining = true);

public sealed record FiscalDeviceStatus(Guid DeviceId, FiscalShiftStatus? OpenShift, FiscalStorageStatus Storage,
    string? Attention = null, bool CanOpenShift = true)
{
    // Serial diagnostics intentionally do not open the local shift journal.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HardwareShiftOpen { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? HardwareShiftNumber { get; init; }
}

public sealed partial class CashFiscalEmulator
{
    public Task<FiscalDeviceStatus> ReadStatusAsync(CancellationToken token) =>
        Task.Run(() => RunOperation(ReadStatus, token), token);

    private FiscalDeviceStatus ReadStatus(SqliteTransaction transaction, Guid deviceId)
    {
        var now = _clock.GetUtcNow();
        FiscalShiftStatus? openShift = null;
        if (ReadOpenShift(transaction, deviceId) is { } shift)
        {
            var closesBy = shift.OpenedAt.AddHours(24);
            openShift = new FiscalShiftStatus(shift, closesBy, GetLimitState(closesBy - now, TimeSpan.FromHours(1)));
        }

        using var query = Command(transaction, """
            SELECT expires_at, document_capacity - coalesce((SELECT max(document_number) FROM fiscal_emulator_sale), 0)
            FROM fiscal_emulator_storage WHERE singleton = 1;
            """);
        using var row = query.ExecuteReader();
        if (!row.Read())
        {
            throw new InvalidDataException("Fiscal storage metadata is missing.");
        }

        var expiresAt = ReadFiscalTime(row, 0);
        var remaining = Math.Max(0, row.GetInt64(1));
        var capacity = remaining switch
        {
            0 => FiscalLimitState.Reached,
            <= 100 => FiscalLimitState.Approaching,
            _ => FiscalLimitState.Normal
        };
        var storage = new FiscalStorageStatus(expiresAt, remaining,
            GetLimitState(expiresAt - now, TimeSpan.FromDays(30)), capacity);
        return new FiscalDeviceStatus(deviceId, openShift, storage);
    }

    private void InitializeFiscalStorage(SqliteTransaction transaction)
    {
        using var version = Command(transaction, "PRAGMA user_version;");
        if ((long)version.ExecuteScalar()! >= 6)
        {
            return;
        }

        using var schema = Command(transaction, """
            CREATE TABLE fiscal_emulator_storage (
                singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
                expires_at TEXT NOT NULL,
                document_capacity INTEGER NOT NULL CHECK (document_capacity > 0)
            );
            INSERT INTO fiscal_emulator_storage(singleton, expires_at, document_capacity)
            VALUES (1, $expires, $capacity);
            PRAGMA user_version = 6;
            """, ("$expires", FormatFiscalTime(_clock.GetUtcNow().AddDays(365))), ("$capacity", _documentCapacity));
        schema.ExecuteNonQuery();
    }

    private static FiscalLimitState GetLimitState(TimeSpan remaining, TimeSpan warning) =>
        remaining <= TimeSpan.Zero ? FiscalLimitState.Reached
        : remaining <= warning ? FiscalLimitState.Approaching
        : FiscalLimitState.Normal;
}

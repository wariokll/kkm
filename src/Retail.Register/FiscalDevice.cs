using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Retail.Register;

public sealed record FiscalSaleConfirmation(Guid ReceiptId, Guid DeviceId, long DocumentNumber, DateTimeOffset ConfirmedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ShiftId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? OriginalReceiptId = null);

public interface ICashFiscalDevice
{
    // A repeat for this receipt returns the existing confirmation. An uncertain device outcome must be reconciled before issuing a new document.
    Task<FiscalSaleConfirmation> FiscalizeSaleAsync(CashReceipt receipt, CancellationToken token);
}

public sealed partial class CashFiscalEmulator(string databasePath, TimeProvider? clock = null, long documentCapacity = 100_000)
    : IMarkingFiscalDevice
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly long _documentCapacity = documentCapacity > 0 ? documentCapacity
        : throw new ArgumentOutOfRangeException(nameof(documentCapacity));

    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = databasePath, DefaultTimeout = 5, Pooling = false
    }.ToString();

    public Task<FiscalSaleConfirmation> FiscalizeSaleAsync(CashReceipt receipt, CancellationToken token) =>
        Task.Run(() => FiscalizeSale(receipt, token), token);

    private FiscalSaleConfirmation FiscalizeSale(CashReceipt receipt, CancellationToken token) =>
        RunOperation((transaction, deviceId) => IssueReceipt(transaction, deviceId, receipt), token);

    private FiscalSaleConfirmation IssueReceipt(SqliteTransaction transaction, Guid deviceId, CashReceipt receipt)
    {
        if (FindMarkedCancellation(transaction, receipt.Id) is not null)
        {
            throw new InvalidDataException("The marked fiscal receipt was cancelled.");
        }
        var payload = JsonSerializer.SerializeToUtf8Bytes(receipt);
        using var lookup = Command(transaction, """
            SELECT document_number, payload, confirmed_at, shift_id, return_of
            FROM fiscal_emulator_sale WHERE receipt_id = $receipt;
            """, ("$receipt", receipt.Id.ToString()));
        using (var row = lookup.ExecuteReader())
        {
            if (row.Read())
            {
                if (!row.GetFieldValue<byte[]>(1).AsSpan().SequenceEqual(payload))
                {
                    throw new InvalidDataException("A fiscal document already exists for a different receipt payload.");
                }

                return new FiscalSaleConfirmation(receipt.Id, deviceId, row.GetInt64(0), ReadFiscalTime(row, 2),
                    row.IsDBNull(3) ? null : Guid.Parse(row.GetString(3)), row.IsDBNull(4) ? null : Guid.Parse(row.GetString(4)));
            }
        }

        var shift = ReadOpenShift(transaction, deviceId) ?? throw new FiscalShiftException(FiscalShiftError.NoOpenShift);
        if (receipt.ShiftId is { } expected && shift.Id != expected)
        {
            throw new FiscalShiftException(FiscalShiftError.DifferentShift);
        }
        if (receipt.Marking is { } marking && (marking.DeviceId != deviceId || receipt.ShiftId != shift.Id))
        {
            throw new InvalidDataException("The marking authorization is bound to another fiscal device or shift.");
        }
        var marked = FiscalMarking.Positions(receipt);
        if (receipt.EgaisSale is { } egais && (egais.Signature.Length == 0 || egais.VerificationUrl.Length == 0
            || egais.FiscalDocument != NextEgaisDocument(transaction, shift)))
        {
            throw new InvalidDataException("The EGAIS signature does not match the next fiscal document.");
        }

        if (receipt.OriginalReceiptId is { } original)
        {
            CheckFiscalReturn(transaction, shift, receipt, original);
        }
        else if (receipt.BonusPaymentKopecks > 0 && (receipt.BonusReservationId is null || receipt.CashTotalKopecks < 0
            || receipt.CashReceivedKopecks - receipt.ChangeKopecks != receipt.CashTotalKopecks))
        {
            throw new InvalidDataException("Cash and bonus payments do not match the fiscal receipt.");
        }
        else if (receipt.TerminalOperationId.HasValue && (receipt.TotalKopecks <= 0 || receipt.CashReceivedKopecks != 0
            || receipt.ChangeKopecks != 0 || receipt.BonusPaymentKopecks != 0))
        {
            throw new InvalidDataException("Card payment does not match the fiscal receipt.");
        }

        var now = _clock.GetUtcNow();
        using var issue = Command(transaction, """
            INSERT INTO fiscal_emulator_sale(receipt_id, payload, confirmed_at, shift_id, total_kopecks, vat_kopecks, return_of,
                bonus_payment_kopecks, card_payment_kopecks)
            VALUES ($receipt, $payload, $now, $shift, $total, $vat, $original, $bonus, $card) RETURNING document_number;
            """, ("$receipt", receipt.Id.ToString()), ("$payload", payload), ("$now", FormatFiscalTime(now)),
            ("$shift", shift.Id.ToString()), ("$total", receipt.TotalKopecks), ("$vat", receipt.VatKopecks),
            ("$original", (object?)receipt.OriginalReceiptId?.ToString() ?? DBNull.Value), ("$bonus", receipt.BonusPaymentKopecks),
            ("$card", receipt.CardTotalKopecks));
        var document = (long)issue.ExecuteScalar()!;
        if (marked.Length != 0)
        {
            using var writeMarks = Command(transaction, """
                INSERT INTO fiscal_emulator_marked_sale(document_number, positions) VALUES ($document, $positions);
                """, ("$document", document), ("$positions", JsonSerializer.SerializeToUtf8Bytes(marked)));
            writeMarks.ExecuteNonQuery();
        }
        return new FiscalSaleConfirmation(receipt.Id, deviceId, document, now, shift.Id, receipt.OriginalReceiptId);
    }

    public Task<MarkedFiscalCancellation> CancelMarkedReceiptAsync(Guid receiptId, Guid deviceId, Guid shiftId, CancellationToken token) =>
        Task.Run(() => RunOperation((transaction, actualDevice) =>
        {
            if (deviceId != actualDevice)
            {
                return MarkedFiscalCancellation.Unknown;
            }
            if (FindMarkedCancellation(transaction, receiptId) is { } cancelledShift)
            {
                return cancelledShift == shiftId ? MarkedFiscalCancellation.Cancelled : MarkedFiscalCancellation.Unknown;
            }
            using var fiscal = Command(transaction, "SELECT shift_id FROM fiscal_emulator_sale WHERE receipt_id = $id;",
                ("$id", receiptId.ToString()));
            if (fiscal.ExecuteScalar() is string issued)
            {
                return issued == shiftId.ToString() ? MarkedFiscalCancellation.Fiscalized : MarkedFiscalCancellation.Unknown;
            }
            if (ReadOpenShift(transaction, deviceId)?.Id != shiftId)
            {
                return MarkedFiscalCancellation.Unknown;
            }
            using var cancel = Command(transaction, """
                INSERT INTO fiscal_emulator_marked_cancelled(receipt_id, shift_id) VALUES ($id, $shift);
                """, ("$id", receiptId.ToString()), ("$shift", shiftId.ToString()));
            cancel.ExecuteNonQuery();
            return MarkedFiscalCancellation.Cancelled;
        }, token), token);

    private static Guid? FindMarkedCancellation(SqliteTransaction transaction, Guid receiptId)
    {
        using var query = Command(transaction, "SELECT shift_id FROM fiscal_emulator_marked_cancelled WHERE receipt_id = $id;",
            ("$id", receiptId.ToString()));
        return query.ExecuteScalar() is string shift ? Guid.Parse(shift) : null;
    }

    public Task<IReadOnlyList<FiscalMarkedPosition>> ReadMarkedPositionsAsync(Guid receiptId, CancellationToken token) =>
        Task.Run(() => RunOperation<IReadOnlyList<FiscalMarkedPosition>>((transaction, _) =>
        {
            using var query = Command(transaction, """
                SELECT m.positions FROM fiscal_emulator_marked_sale AS m
                JOIN fiscal_emulator_sale AS r ON r.document_number = m.document_number WHERE r.receipt_id = $id;
                """, ("$id", receiptId.ToString()));
            return query.ExecuteScalar() is byte[] data ? JsonSerializer.Deserialize<FiscalMarkedPosition[]>(data)! : [];
        }, token), token);

    private T RunOperation<T>(Func<SqliteTransaction, Guid, T> operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var settings = connection.CreateCommand();
        settings.CommandText = "PRAGMA synchronous=FULL;";
        settings.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var schema = Command(transaction, """
            CREATE TABLE IF NOT EXISTS fiscal_emulator_device (
                singleton INTEGER PRIMARY KEY CHECK (singleton = 1), id TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS fiscal_emulator_sale (
                document_number INTEGER PRIMARY KEY, receipt_id TEXT NOT NULL UNIQUE,
                payload BLOB NOT NULL, confirmed_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS fiscal_emulator_marked_sale (
                document_number INTEGER PRIMARY KEY REFERENCES fiscal_emulator_sale(document_number),
                positions BLOB NOT NULL
            );
            CREATE TABLE IF NOT EXISTS fiscal_emulator_marked_cancelled (
                receipt_id TEXT PRIMARY KEY NOT NULL,
                shift_id TEXT NOT NULL
            );
            INSERT INTO fiscal_emulator_device(singleton, id) VALUES (1, $device) ON CONFLICT DO NOTHING;
            """, ("$device", Guid.CreateVersion7().ToString()));
        schema.ExecuteNonQuery();
        InitializeShifts(transaction);
        InitializeFiscalReturns(transaction);
        InitializeFiscalBonusPayments(transaction);
        InitializeFiscalCardPayments(transaction);
        InitializeFiscalStorage(transaction);
        using var device = Command(transaction, "SELECT id FROM fiscal_emulator_device WHERE singleton = 1;");
        var deviceId = Guid.Parse((string)device.ExecuteScalar()!);
        var result = operation(transaction, deviceId);
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        return result;
    }

    private static DateTimeOffset ReadFiscalTime(SqliteDataReader row, int field) =>
        DateTimeOffset.ParseExact(row.GetString(field), "O", CultureInfo.InvariantCulture);

    private static string FormatFiscalTime(DateTimeOffset time) => time.ToString("O", CultureInfo.InvariantCulture);

    private static SqliteCommand Command(SqliteTransaction transaction, string sql,
        params (string Name, object Value)[] parameters)
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return command;
    }
}

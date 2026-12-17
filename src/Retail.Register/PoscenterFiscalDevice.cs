using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CSharp.RuntimeBinder;
using Microsoft.Data.Sqlite;
using static Retail.Register.PoscenterFiscalJournal;

namespace Retail.Register;

public sealed class PoscenterFiscalDevice : IMarkingFiscalDevice
{
    private readonly PoscenterFiscalJournal _journal;
    private readonly Func<IPoscenterDriver> _connect;
    private readonly TimeProvider _clock;

    public PoscenterFiscalDevice(string databasePath, IPAddress address, int port = 7778, int? password = null, int? taxSystem = null)
        : this(databasePath, PoscenterConnection.Tcp(address, port), password, taxSystem)
    {
    }

    internal PoscenterFiscalDevice(string databasePath, PoscenterConnection connection, int? password, int? taxSystem)
        : this(databasePath, () => Connect(connection, password, taxSystem))
    {
        if (connection.IsSerial)
        {
            throw new PoscenterException("Последовательное подключение ККТ доступно только для --kkt-status.");
        }
    }

    private static IPoscenterDriver Connect(PoscenterConnection connection, int? password, int? taxSystem = null) =>
        OperatingSystem.IsWindows()
            ? new PoscenterDriver(connection, password, taxSystem)
            : throw new PoscenterException("Драйвер ПОСЦЕНТР работает в Windows.");

    internal static FiscalDeviceStatus ReadSerialStatus(PoscenterConnection connection, int? password)
    {
        if (!connection.IsSerial)
        {
            throw new ArgumentException("Expected a serial POSCenter connection.", nameof(connection));
        }
        return ReadSerialStatus(() => Connect(connection, password));
    }

    internal static FiscalDeviceStatus ReadSerialStatus(Func<IPoscenterDriver> connect)
    {
        try
        {
            using var driver = connect();
            var state = driver.ReadState();
            var attention = state.FiscalMode != 3 ? "ФН вне фискального режима."
                : state.CurrentDocument != 0 ? "ККТ сообщает о незавершённом документе."
                : null;
            return new FiscalDeviceStatus(state.DeviceId, null, ReadStorageStatus(driver, state, TimeProvider.System.GetUtcNow()),
                attention, CanOpenShift: false)
            {
                HardwareShiftOpen = state.ShiftOpen,
                HardwareShiftNumber = state.ShiftOpen && state.ShiftNumber > 0 ? state.ShiftNumber : null
            };
        }
        catch (Exception problem) when (problem is COMException or RuntimeBinderException)
        {
            throw new PoscenterException("Обмен с драйвером ПОСЦЕНТР прервался. Проверьте связь с ККТ.", problem);
        }
    }

    internal PoscenterFiscalDevice(string databasePath, Func<IPoscenterDriver> connect, TimeProvider? clock = null)
    {
        _journal = new PoscenterFiscalJournal(databasePath);
        _connect = connect;
        _clock = clock ?? TimeProvider.System;
    }

    public Task<FiscalDeviceStatus> ReadStatusAsync(CancellationToken token) => Access((journal, driver, state) =>
    {
        var pending = Pending(journal);
        var tracked = TrackedShift(journal);
        var open = (tracked is not null && MatchesShift(state, tracked)) || pending?.Kind == "close" ? tracked : null;
        var attention = state.FiscalMode != 3 ? "ФН требуется ввести в фискальный режим на подготовленном стенде."
            : pending is not null ? "ККТ ожидает сверку незавершённой операции."
            : state.CurrentDocument != 0 || state.ShiftOpen != (open is not null) || (tracked is not null && open is null)
                ? "Состояние ККТ требует сверки с локальным журналом." : null;
        var now = ValidTime(state.Time);
        return new FiscalDeviceStatus(state.DeviceId, open is null ? null : new FiscalShiftStatus(open, open.OpenedAt.AddHours(24),
            Limit(open.OpenedAt.AddHours(24), now, TimeSpan.FromHours(1))), ReadStorageStatus(driver, state, now), attention,
            CanOpenShift: state.FiscalMode == 3 && (pending?.Kind == "open" || attention is null && !state.ShiftOpen));
    }, token);

    private static FiscalStorageStatus ReadStorageStatus(IPoscenterDriver driver, PoscenterState state, DateTimeOffset fallback)
    {
        var storage = state.FiscalMode == 3 ? driver.ReadStorage() : new PoscenterStorage(null, null);
        var now = state.Time.Year > 1970 ? state.Time : fallback;
        return new FiscalStorageStatus(storage.Expiration ?? default, storage.DocumentsRemaining ?? 0,
            storage.Expiration is { } expires ? Limit(expires, now, TimeSpan.FromDays(30)) : FiscalLimitState.Normal,
            storage.DocumentsRemaining == 0 ? FiscalLimitState.Reached
                : storage.DocumentsRemaining is <= 100 || (state.WarningFlags & 4) != 0 ? FiscalLimitState.Approaching : FiscalLimitState.Normal,
            storage.Expiration.HasValue, storage.DocumentsRemaining.HasValue);
    }

    public Task<FiscalShift?> GetOpenShiftAsync(CancellationToken token) => Access((journal, _, state) =>
        AvailableShift(journal, state), token);

    public Task<FiscalShift?> GetOpenShiftForPaymentAsync(CancellationToken token) => GetPaymentShiftAsync(marked: false, token);

    public Task<FiscalShift?> GetOpenShiftForMarkedPaymentAsync(CancellationToken token) => GetPaymentShiftAsync(marked: true, token);

    private Task<FiscalShift?> GetPaymentShiftAsync(bool marked, CancellationToken token) => Access((journal, driver, state) =>
    {
        var shift = AvailableShift(journal, state);
        if (shift is not null)
        {
            var now = ValidTime(state.Time);
            var storage = driver.ReadStorage();
            if (shift.OpenedAt.AddHours(24) <= now || storage.Expiration is { } expires && expires <= now
                || storage.DocumentsRemaining == 0)
            {
                throw new PoscenterException("ККТ достигла предела смены или ресурса ФН. Проверьте состояние устройства.");
            }
            driver.ValidateSalesConfiguration();
            if (marked)
            {
                driver.ValidateMarkingConfiguration();
            }
        }
        return shift;
    }, token);

    private static FiscalShift? AvailableShift(SqliteConnection journal, PoscenterState state)
    {
        if (state.FiscalMode != 3 || Pending(journal) is not null || state.CurrentDocument != 0)
        {
            return null;
        }
        var shift = TrackedShift(journal);
        return shift is not null && MatchesShift(state, shift) ? shift : null;
    }

    public Task<FiscalShift> OpenShiftAsync(Guid operationId, FiscalOperator actor, CancellationToken token) =>
        Access((journal, driver, state) =>
        {
            if (Find(journal, operationId, "open") is { Result: { } existing })
            {
                var previous = Read<FiscalShift>(existing);
                return previous.OpenedBy == actor ? previous : throw Conflict();
            }
            CheckReady(state);
            if (Pending(journal) is { } pending)
            {
                if (pending.Kind != "open")
                {
                    throw Uncertain();
                }
                return ConfirmOpen(journal, driver, state, pending);
            }
            if (state.ShiftOpen || TrackedShift(journal) is not null)
            {
                throw new FiscalShiftException(FiscalShiftError.AlreadyOpen);
            }
            CheckIdle(state);
            var input = new OpenCommand(actor, driver.ReadDrawer());
            var bytes = JsonSerializer.SerializeToUtf8Bytes(input);
            var operation = new PoscenterOperation(operationId, "open", operationId, bytes, state.LastDocument, null);
            Start(journal, operationId, operation.Kind, operationId, bytes, operation.Before);
            driver.OpenShift();
            return ConfirmOpen(journal, driver, driver.ReadState(), operation);
        }, token);

    private static FiscalShift ConfirmOpen(SqliteConnection journal, IPoscenterDriver driver, PoscenterState state, PoscenterOperation pending)
    {
        if (!state.ShiftOpen || state.LastDocument != pending.Before + 1 || state.CurrentDocument != 0)
        {
            throw Uncertain();
        }
        var document = driver.ReadDocument(state.LastDocument);
        if (document.Kind != 2 || document.Number != state.LastDocument || document.ShiftNumber != state.ShiftNumber)
        {
            throw Uncertain();
        }
        var input = Read<OpenCommand>(pending.Input);
        return Complete(journal, pending.Id, new FiscalShift(pending.ShiftId, state.DeviceId, document.ShiftNumber, document.At,
            input.Actor, input.OpeningCash));
    }

    public Task<FiscalShiftReport> ReadXReportAsync(Guid shiftId, FiscalOperator actor, CancellationToken token) =>
        Access((journal, driver, state) =>
        {
            CheckIdle(state);
            if (Pending(journal) is not null)
            {
                throw Uncertain();
            }
            var shift = RequireShift(journal, state, shiftId);
            var report = Report(journal, shift, actor, ValidTime(state.Time), driver.ReadDrawer(), closing: false);
            driver.PrintXReport();
            return report;
        }, token);

    public Task<decimal> ReadDrawerBalanceAsync(Guid shiftId, FiscalOperator actor, CancellationToken token) =>
        Access((journal, driver, state) =>
        {
            RequireShift(journal, state, shiftId);
            return driver.ReadDrawer();
        }, token);

    public Task<FiscalShiftReport> CloseShiftAsync(Guid shiftId, FiscalOperator actor, CancellationToken token) =>
        Access((journal, driver, state) =>
        {
            var id = new Guid(SHA256.HashData(shiftId.ToByteArray()).AsSpan(0, 16));
            if (Find(journal, id, "close") is { Result: { } result })
            {
                return Read<FiscalShiftReport>(result);
            }
            CheckReady(state);
            if (Pending(journal) is { } pending)
            {
                return pending.Id == id && pending.Kind == "close" ? ConfirmClose(journal, driver, state, pending) : throw Uncertain();
            }
            CheckIdle(state);
            var shift = RequireShift(journal, state, shiftId);
            var report = Report(journal, shift, actor, ValidTime(state.Time), driver.ReadDrawer(), closing: true);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(report);
            var operation = new PoscenterOperation(id, "close", shift.Id, bytes, state.LastDocument, null);
            Start(journal, id, operation.Kind, shiftId, bytes, operation.Before);
            driver.CloseShift();
            return ConfirmClose(journal, driver, driver.ReadState(), operation);
        }, token);

    private static FiscalShiftReport ConfirmClose(SqliteConnection journal, IPoscenterDriver driver, PoscenterState state, PoscenterOperation pending)
    {
        if (state.ShiftOpen || state.LastDocument != pending.Before + 1 || state.CurrentDocument != 0)
        {
            throw Uncertain();
        }
        var document = driver.ReadDocument(state.LastDocument);
        var report = Read<FiscalShiftReport>(pending.Input);
        if (document.Kind != 5 || document.Number != state.LastDocument || document.ShiftNumber != report.Shift.Number)
        {
            throw Uncertain();
        }
        return Complete(journal, pending.Id, report with { GeneratedAt = document.At });
    }

    public Task<FiscalShiftReport> ReadLastZReportAsync(CancellationToken token) => Local(journal =>
        Latest(journal, "close") is { Result: { } bytes } ? Read<FiscalShiftReport>(bytes)
            : throw new FiscalShiftException(FiscalShiftError.NoClosedShift), token);

    public Task<FiscalCashMovement?> ReadLastCashMovementAsync(CancellationToken token) => Local(journal =>
        Latest(journal, "cash") is { Result: { } bytes } ? Read<FiscalCashMovement>(bytes) : null, token);

    public Task<FiscalCashMovement> MoveCashAsync(Guid operationId, Guid shiftId, FiscalOperator actor, FiscalCashMovementKind kind,
        long amountKopecks, CancellationToken token) => Access((journal, driver, state) =>
    {
        if (amountKopecks <= 0 || kind is not (FiscalCashMovementKind.Deposit or FiscalCashMovementKind.Withdrawal))
        {
            throw new FiscalShiftException(FiscalShiftError.InvalidCashMovement);
        }
        var command = new DrawerCommand(shiftId, actor, kind, amountKopecks);
        var input = JsonSerializer.SerializeToUtf8Bytes(command);
        var saved = Find(journal, operationId, "cash");
        if (saved is not null)
        {
            CheckInput(saved, input);
            if (saved.Result is { } result)
            {
                return Read<FiscalCashMovement>(result);
            }
        }
        CheckIdle(state);
        RequireShift(journal, state, shiftId);
        var pending = Pending(journal);
        if (pending is not null)
        {
            if (pending.Kind != "cash" || pending.ShiftId != shiftId || !pending.Input.AsSpan().SequenceEqual(input))
            {
                throw Uncertain();
            }
            return ConfirmCash(journal, driver, state, pending.Id, command, pending.Before);
        }
        var before = checked((long)driver.ReadDrawer());
        if (kind == FiscalCashMovementKind.Withdrawal && amountKopecks > before)
        {
            throw new FiscalShiftException(FiscalShiftError.InsufficientDrawerCash);
        }
        Start(journal, operationId, "cash", shiftId, input, before);
        driver.MoveCash(kind, amountKopecks);
        return ConfirmCash(journal, driver, driver.ReadState(), operationId, command, before);
    }, token);

    private FiscalCashMovement ConfirmCash(SqliteConnection journal, IPoscenterDriver driver, PoscenterState state, Guid id, DrawerCommand command,
        long before)
    {
        RequireShift(journal, state, command.ShiftId);
        var balance = driver.ReadDrawer();
        var expected = before + (command.Kind == FiscalCashMovementKind.Deposit ? (decimal)command.Amount : -command.Amount);
        if (balance != expected)
        {
            throw Uncertain();
        }
        return Complete(journal, id, new FiscalCashMovement(id, command.ShiftId, command.Kind, command.Amount, command.Actor,
            ValidTime(state.Time), balance));
    }

    public Task<FiscalSaleConfirmation> FiscalizeSaleAsync(CashReceipt receipt, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(receipt);
        return Access((journal, driver, state) => IssueReceipt(journal, driver, state, receipt, bytes, token), token, journal =>
        {
            if (Find(journal, receipt.Id, "receipt") is not { Result: { } result } existing)
            {
                return null;
            }
            CheckInput(existing, bytes);
            return Read<FiscalSaleConfirmation>(result);
        });
    }

    public async Task<MarkedFiscalCancellation> CancelMarkedReceiptAsync(Guid receiptId, Guid deviceId, Guid shiftId,
        CancellationToken token) =>
        await Access<MarkedFiscalCancellation?>((journal, driver, state) =>
        {
            if (state.DeviceId != deviceId)
            {
                return MarkedFiscalCancellation.Unknown;
            }
            var closing = Find(journal, receiptId, "receipt");
            if (closing is { Result: not null })
            {
                return closing.ShiftId == shiftId ? MarkedFiscalCancellation.Fiscalized : MarkedFiscalCancellation.Unknown;
            }
            var pending = Pending(journal);
            if (pending is not null && (pending.Id != receiptId || pending.ShiftId != shiftId
                || pending.Kind is not ("prepare" or "receipt")
                || Read<CashReceipt>(pending.Input) is not { Marking: not null, OriginalReceiptId: null }))
            {
                return MarkedFiscalCancellation.Unknown;
            }
            if (closing is not null && state.LastDocument > closing.Before)
            {
                try
                {
                    ConfirmReceipt(journal, driver, state, Read<CashReceipt>(closing.Input), closing.Before, null);
                    return MarkedFiscalCancellation.Fiscalized;
                }
                catch (PoscenterException)
                {
                    return MarkedFiscalCancellation.Unknown;
                }
            }
            if (TrackedShift(journal) is not { } shift || shift.Id != shiftId || !MatchesShift(state, shift)
                || state.FiscalMode != 3 || (pending is null ? state.CurrentDocument != 0
                    : state.LastDocument != pending.Before || state.CurrentDocument is not (0 or 3)))
            {
                return MarkedFiscalCancellation.Unknown;
            }

            if (pending is not null)
            {
                ClearReceiptOnDevice(driver, state, pending.Before, marked: true);
            }
            RecordMarkedCancellation(journal, receiptId, shiftId, state.LastDocument);
            return MarkedFiscalCancellation.Cancelled;
        }, token, journal => Find(journal, receiptId, "marked_cancelled") is { } cancelled
            ? cancelled.ShiftId == shiftId && BoundTo(journal, deviceId)
                ? MarkedFiscalCancellation.Cancelled : MarkedFiscalCancellation.Unknown
            : null).ConfigureAwait(false) ?? MarkedFiscalCancellation.Unknown;

    private static FiscalSaleConfirmation IssueReceipt(SqliteConnection journal, IPoscenterDriver driver, PoscenterState state,
        CashReceipt receipt, byte[] bytes, CancellationToken token)
    {
        if (Find(journal, receipt.Id, "marked_cancelled") is not null)
        {
            throw new PoscenterException("Маркированный чек отменён.");
        }
        if (Find(journal, receipt.Id, "receipt") is { } existing)
        {
            CheckInput(existing, bytes);
            return ConfirmReceipt(journal, driver, state, receipt, existing.Before, null);
        }
        CheckReady(state);
        var shift = RequireShift(journal, state, receipt.ShiftId);
        ValidateReceipt(journal, receipt);
        var positions = FiscalMarking.Positions(receipt);
        var marked = receipt.Marking is not null;
        if (receipt.Marking is { } authorization && (authorization.DeviceId != state.DeviceId || receipt.ShiftId is null))
        {
            throw new PoscenterException("Проверка маркировки относится к другой ККТ или смене.");
        }
        if (Pending(journal) is { } pending)
        {
            if (pending.Kind != "prepare" || pending.Id != receipt.Id)
            {
                throw Uncertain();
            }
            CheckInput(pending, bytes);
            ClearPreparation(journal, driver, state, pending.Id, pending.Before, marked);
            state = driver.ReadState();
        }
        CheckIdle(state);
        if (marked && receipt.OriginalReceiptId is null)
        {
            var lastCheck = receipt.Lines.SelectMany(line => line.MarkingCodes ?? []).Max(code => code.CheckedAtUnixMilliseconds);
            if (state.Time.ToUnixTimeSeconds() < lastCheck / 1000)
            {
                throw new PoscenterException("Время ККТ отстаёт от времени проверки маркировки. Проверьте часы ККТ.");
            }
        }
        if (marked)
        {
            driver.ValidateMarkingConfiguration();
        }
        Start(journal, receipt.Id, "prepare", shift.Id, bytes, state.LastDocument);
        try
        {
            driver.PrepareReceipt(receipt, positions, token);
            token.ThrowIfCancellationRequested();
        }
        catch (Exception problem) when (problem is PoscenterException or COMException or RuntimeBinderException or OperationCanceledException)
        {
            ClearPreparation(journal, driver, driver.ReadState(), receipt.Id, state.LastDocument, marked);
            throw;
        }
        MarkClosingReceipt(journal, receipt.Id);
        var printed = driver.CommitReceipt(receipt);
        return ConfirmReceipt(journal, driver, driver.ReadState(), receipt, state.LastDocument, printed);
    }

    private static void ClearPreparation(SqliteConnection journal, IPoscenterDriver driver, PoscenterState state, Guid receiptId,
        long before, bool marked)
    {
        ClearReceiptOnDevice(driver, state, before, marked);
        ClearUncommittedReceipt(journal, receiptId);
    }

    private static void ClearReceiptOnDevice(IPoscenterDriver driver, PoscenterState state, long before, bool marked)
    {
        if (state.LastDocument != before || state.CurrentDocument is not (0 or 3))
        {
            throw Uncertain();
        }
        if (state.CurrentDocument == 3)
        {
            driver.CancelReceipt();
            var after = driver.ReadState();
            if (after.CurrentDocument != 0 || after.LastDocument != before)
            {
                throw Uncertain();
            }
        }
        if (marked)
        {
            driver.ClearMarkingBuffer();
        }
    }

    private static FiscalSaleConfirmation ConfirmReceipt(SqliteConnection journal, IPoscenterDriver driver, PoscenterState state,
        CashReceipt receipt, long before, int? acknowledged)
    {
        var number = checked((int)(before + 1));
        if (state.LastDocument < number || acknowledged.HasValue && acknowledged != number)
        {
            throw Uncertain();
        }
        var document = driver.ReadDocument(number);
        if (document is not { Kind: 3 } || document.Number != number || document.TotalKopecks != receipt.TotalKopecks
            || document.OperationType != (receipt.OriginalReceiptId.HasValue ? 2 : 1)
            || !acknowledged.HasValue && !driver.HasReceiptReference(number, receipt.Id))
        {
            throw Uncertain();
        }
        return Complete(journal, receipt.Id, new FiscalSaleConfirmation(receipt.Id, state.DeviceId, number, document.At,
            receipt.ShiftId, receipt.OriginalReceiptId));
    }

    public static void ValidateLines(IEnumerable<BasketLine> lines)
    {
        foreach (var line in lines)
        {
            _ = PoscenterReceipt.Tax(line.Price);
            if (line.QuantityMilli <= 0 || line.TotalKopecks < 0 || line.VatKopecks < 0 || line.VatKopecks > line.TotalKopecks
                || string.IsNullOrWhiteSpace(line.Product.Name) || line.Product.Name.StartsWith("//", StringComparison.Ordinal))
            {
                throw new PoscenterException("Проверьте наименование, количество, сумму и НДС позиции чека.");
            }
            if (line.MarkingCodes is { Count: > 0 } marks
                && (line.QuantityMilli != marks.Count * 1000L || marks.Any(mark => mark.Code.Length > PoscenterReceiptCommands.MaxMarkLength)))
            {
                throw new PoscenterException("Для каждой упаковки нужен отдельный код маркировки, поддерживаемый ККТ.");
            }
        }
    }

    private static void ValidateReceipt(SqliteConnection journal, CashReceipt receipt)
    {
        ValidateLines(receipt.Lines);
        if (receipt.Marking is null && receipt.Lines.Any(line => line.MarkingCodes is { Count: > 0 }))
        {
            throw new PoscenterException("Для маркированного чека нужно подтверждение проверки перед оплатой.");
        }
        if (receipt.TerminalOperationId.HasValue || receipt.BonusPaymentKopecks != 0)
        {
            throw new PoscenterException("На подключённой ККТ настроена оплата наличными.");
        }
        if (receipt.Lines.Length == 0 || receipt.TotalKopecks < 0 || receipt.CashTotalKopecks < 0
            || receipt.Lines.Sum(line => line.TotalKopecks) != receipt.TotalKopecks
            || receipt.Lines.Sum(line => line.VatKopecks) != receipt.VatKopecks
            || (receipt.OriginalReceiptId.HasValue ? receipt.CashReceivedKopecks != 0 || receipt.ChangeKopecks != 0
                : receipt.CashReceivedKopecks - receipt.ChangeKopecks != receipt.CashTotalKopecks))
        {
            throw new PoscenterException("Оплата и итоги чека не совпадают.");
        }
        if (receipt.OriginalReceiptId is not { } original)
        {
            return;
        }
        if (Find(journal, original, "receipt") is not { Result: not null } sale)
        {
            throw new PoscenterException("Исходный чек отсутствует в журнале этой ККТ.");
        }
        if (receipt.Marking is not null)
        {
            var source = Read<CashReceipt>(sale.Input);
            if (source is not { OriginalReceiptId: null, Marking: not null } || source.RegisterId != receipt.RegisterId
                || source.Origin != receipt.Origin || source.WarehouseId != receipt.WarehouseId)
            {
                throw new CashReturnException(CashReturnError.OriginalUnavailable);
            }
            CashReturnPricing.ValidateFiscalReturn(source, CompletedReturns(journal, original), receipt);
        }
    }

    private static FiscalShiftReport Report(SqliteConnection journal, FiscalShift shift, FiscalOperator actor, DateTimeOffset at, decimal drawer,
        bool closing)
    {
        var receipts = InShift<CashReceipt>(journal, shift.Id, "receipt", readInput: true);
        var sales = receipts.Where(receipt => !receipt.OriginalReceiptId.HasValue).ToArray();
        var returns = receipts.Where(receipt => receipt.OriginalReceiptId.HasValue).ToArray();
        var cash = InShift<FiscalCashMovement>(journal, shift.Id, "cash", readInput: false);
        return new FiscalShiftReport(shift, at, actor, sales.Length, sales.Sum(receipt => (decimal)receipt.TotalKopecks),
            sales.Sum(receipt => (decimal)receipt.VatKopecks), closing,
            new FiscalCashTotals(shift.OpeningCashKopecks, cash.Where(row => row.Kind == FiscalCashMovementKind.Deposit).Sum(row => (decimal)row.AmountKopecks),
                cash.Where(row => row.Kind == FiscalCashMovementKind.Withdrawal).Sum(row => (decimal)row.AmountKopecks), drawer),
            new FiscalReturnTotals(returns.Length, returns.Sum(receipt => (decimal)receipt.TotalKopecks),
                returns.Sum(receipt => (decimal)receipt.VatKopecks)), sales.Sum(receipt => (decimal)receipt.BonusPaymentKopecks),
            returns.Sum(receipt => (decimal)receipt.BonusPaymentKopecks), sales.Sum(receipt => (decimal)receipt.CardTotalKopecks),
            returns.Sum(receipt => (decimal)receipt.CardTotalKopecks));
    }

    private static FiscalShift? TrackedShift(SqliteConnection journal)
    {
        var opened = Latest(journal, "open");
        return opened?.Result is { } bytes && Latest(journal, "close")?.ShiftId != opened.ShiftId ? Read<FiscalShift>(bytes) : null;
    }

    private static FiscalShift RequireShift(SqliteConnection journal, PoscenterState state, Guid? id)
    {
        if (!state.ShiftOpen)
        {
            throw new FiscalShiftException(FiscalShiftError.NoOpenShift);
        }
        var shift = TrackedShift(journal);
        return shift is not null && MatchesShift(state, shift) && (id is null || shift.Id == id.Value) ? shift
            : throw new FiscalShiftException(FiscalShiftError.DifferentShift);
    }

    private static bool MatchesShift(PoscenterState state, FiscalShift shift) =>
        state.ShiftOpen && state.ShiftNumber == shift.Number && state.DeviceId == shift.DeviceId;

    private static void CheckReady(PoscenterState state)
    {
        if (state.FiscalMode != 3)
        {
            throw new PoscenterException("ККТ сообщает, что ФН вне фискального режима.");
        }
    }

    private static void CheckIdle(PoscenterState state)
    {
        CheckReady(state);
        if (state.CurrentDocument != 0)
        {
            throw Uncertain();
        }
    }

    private static void CheckInput(PoscenterOperation operation, byte[] input)
    {
        if (!operation.Input.AsSpan().SequenceEqual(input))
        {
            throw Conflict();
        }
    }

    private DateTimeOffset ValidTime(DateTimeOffset time) => time.Year > 1970 ? time : _clock.GetUtcNow();

    private static FiscalLimitState Limit(DateTimeOffset deadline, DateTimeOffset now, TimeSpan warning) =>
        deadline <= now ? FiscalLimitState.Reached : deadline - now <= warning ? FiscalLimitState.Approaching : FiscalLimitState.Normal;

    private static PoscenterException Uncertain() =>
        new("Результат операции ККТ требует сверки. Проверьте журнал ККТ и фискальный документ.");

    private static FiscalShiftException Conflict() => new(FiscalShiftError.OperationConflict);

    private Task<T> Local<T>(Func<SqliteConnection, T> action, CancellationToken token) =>
        Task.Run(() => _journal.Run(action, token), token);

    private Task<T> Access<T>(Func<SqliteConnection, IPoscenterDriver, PoscenterState, T> action, CancellationToken token,
        Func<SqliteConnection, T?>? readSaved = null) =>
        Local(journal =>
        {
            if (readSaved is not null && readSaved(journal) is { } previous)
            {
                return previous;
            }
            try
            {
                using var driver = _connect();
                var state = driver.ReadState();
                Bind(journal, state.DeviceId);
                return action(journal, driver, state);
            }
            catch (Exception problem) when (problem is COMException or RuntimeBinderException)
            {
                throw new PoscenterException("Обмен с драйвером ПОСЦЕНТР прервался. Проверьте связь с ККТ.", problem);
            }
        }, token);

    private sealed record OpenCommand(FiscalOperator Actor, decimal OpeningCash);
    private sealed record DrawerCommand(Guid ShiftId, FiscalOperator Actor, FiscalCashMovementKind Kind, long Amount);
}

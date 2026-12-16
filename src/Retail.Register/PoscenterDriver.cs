using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Retail.Inventory.V1;
using ReceiptPosition = Retail.Register.PoscenterReceiptPosition;

namespace Retail.Register;

public sealed class PoscenterException(string message, Exception? inner = null) : IOException(message, inner);

internal sealed record PoscenterState(Guid DeviceId, int FiscalMode, bool ShiftOpen, int ShiftNumber, int CurrentDocument,
    int LastDocument, int WarningFlags, DateTimeOffset Time);
internal sealed record PoscenterStorage(DateTimeOffset? Expiration, long? DocumentsRemaining);
internal sealed record PoscenterDocument(int Number, int Kind, int ShiftNumber, int OperationType, long TotalKopecks, DateTimeOffset At);

internal interface IPoscenterDriver : IDisposable
{
    PoscenterState ReadState();
    PoscenterStorage ReadStorage();
    PoscenterDocument ReadDocument(int number);
    bool HasReceiptReference(int number, Guid receiptId);
    void ValidateSalesConfiguration();
    void ValidateMarkingConfiguration();
    void ClearMarkingBuffer();
    decimal ReadDrawer();
    void OpenShift();
    void CloseShift();
    void PrintXReport();
    void MoveCash(FiscalCashMovementKind kind, long amount);
    void PrepareReceipt(CashReceipt receipt, FiscalMarkedPosition[] marks, CancellationToken token);
    int CommitReceipt(CashReceipt receipt);
    void CancelReceipt();
}

[SupportedOSPlatform("windows")]
internal sealed class PoscenterDriver : IPoscenterDriver
{
    private readonly object _instance;
    private readonly Mutex _connectionGate;
    private readonly int? _configuredTaxSystem;
    private int _saleTaxSystem;
    private dynamic Driver => _instance;

    public PoscenterDriver(IPAddress host, int port, int? password, int? taxSystem)
    {
        _configuredTaxSystem = taxSystem;
        var endpoint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{host}/{port}")));
        _connectionGate = new Mutex(false, "retail-poscenter-endpoint-" + endpoint);
        var acquired = false;
        try
        {
            try
            {
                acquired = _connectionGate.WaitOne(TimeSpan.FromSeconds(5));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            if (!acquired)
            {
                throw new PoscenterException("ККТ ПОСЦЕНТР занята другой операцией.");
            }
            _instance = CreateDriver();
            try
            {
                Driver.ConnectionType = 6; // TCP socket
                Driver.ProtocolType = 0; // Standard protocol
                Driver.UseIPAddress = true;
                Driver.IPAddress = host.ToString();
                Driver.TCPPort = port;
                Driver.Timeout = 3000;
                Driver.TCPConnectionTimeout = 3000;
                if (password is { } value)
                {
                    Driver.Password = value;
                }
                Check(Driver.Connect(), "Подключение");
            }
            catch
            {
                Marshal.FinalReleaseComObject(_instance);
                throw;
            }
        }
        catch
        {
            if (acquired)
            {
                _connectionGate.ReleaseMutex();
            }
            _connectionGate.Dispose();
            throw;
        }
    }

    private static object CreateDriver()
    {
        try
        {
            var type = Type.GetTypeFromProgID("AddIn.DrvFR", throwOnError: true)!;
            return Activator.CreateInstance(type)!;
        }
        catch (COMException problem)
        {
            throw new PoscenterException("Драйвер ПОСЦЕНТР недоступен. Проверьте установку и разрядность драйвера ККТ.", problem);
        }
    }

    public PoscenterState ReadState()
    {
        Check(Driver.FNGetStatus(), "Состояние ФН");
        var serial = ((string)Driver.SerialNumber).Trim();
        if (serial.Length == 0)
        {
            throw new PoscenterException("ККТ не сообщила идентификатор ФН.");
        }
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("poscenter-fn:" + serial)).AsSpan(0, 16));
        int mode = Driver.FNLifeState;
        int current = Driver.FNCurrentDocument;
        int last = Driver.DocumentNumber;
        int warnings = Driver.FNWarningFlags;
        var time = ReadTime();
        var open = (int)Driver.FNSessionState == 1;
        var shift = 0;
        if (open)
        {
            Check(Driver.FNGetCurrentSessionParams(), "Состояние смены");
            shift = Driver.SessionNumber;
        }
        return new PoscenterState(id, mode, open, shift, current, last, warnings, time);
    }

    public PoscenterStorage ReadStorage()
    {
        var expires = (int)Driver.FNGetExpirationTime() == 0 && ((DateTime)Driver.Date).Year > 1970
            ? new DateTimeOffset(((DateTime)Driver.Date).Date).AddDays(1) : (DateTimeOffset?)null;
        var remaining = (int)Driver.FNGetFreeMemoryResource() == 0 ? (long?)Driver.FN5YearResource : null;
        return new PoscenterStorage(expires, remaining);
    }

    public PoscenterDocument ReadDocument(int number)
    {
        Driver.DocumentNumber = number;
        Check(Driver.FNFindDocument(), "Поиск фискального документа");
        int kind = Driver.DocumentType;
        return new PoscenterDocument(Driver.DocumentNumber, kind, kind is 2 or 5 ? (int)Driver.SessionNumber : 0,
            kind == 3 ? (int)Driver.OperationType : 0, kind == 3 ? Kopecks((decimal)Driver.Summ1) : 0, ReadTime());
    }

    public bool HasReceiptReference(int number, Guid receiptId)
    {
        Driver.RequestDocumentType = 0;
        Driver.ShowTagNumber = true;
        Driver.DocumentNumber = number;
        Check(Driver.FNGetDocumentAsString(), "Чтение фискального документа");
        return ((string)Driver.StringForPrinting).Contains(receiptId.ToString("N"), StringComparison.OrdinalIgnoreCase);
    }

    public void ValidateSalesConfiguration() => _saleTaxSystem = ResolveTaxSystem();

    public void ValidateMarkingConfiguration() => new PoscenterReceiptCommands(_instance, Check).ValidateMarkingConfiguration();

    public void ClearMarkingBuffer() => new PoscenterReceiptCommands(_instance, Check).ClearMarkingBuffer();

    public decimal ReadDrawer()
    {
        Driver.RegisterNumber = 241;
        Check(Driver.GetCashReg(), "Остаток наличных");
        return Kopecks((decimal)Driver.ContentsOfCashRegister);
    }

    public void OpenShift()
    {
        Driver.StringForPrinting = "";
        Check(Driver.FNOpenSession(), "Открытие смены");
    }

    public void CloseShift() => Check(Driver.PrintReportWithCleaning(), "Закрытие смены");

    public void PrintXReport() => Check(Driver.PrintReportWithoutCleaning(), "X-отчёт");

    public void MoveCash(FiscalCashMovementKind kind, long amount)
    {
        Driver.Summ1 = amount / 100m;
        Check(kind == FiscalCashMovementKind.Deposit ? Driver.CashIncome() : Driver.CashOutcome(),
            kind == FiscalCashMovementKind.Deposit ? "Внесение наличных" : "Изъятие наличных");
    }

    public void PrepareReceipt(CashReceipt receipt, FiscalMarkedPosition[] marks, CancellationToken token)
    {
        ValidateSalesConfiguration();
        new PoscenterReceiptCommands(_instance, Check).Prepare(receipt, marks, token);
    }

    public int CommitReceipt(CashReceipt receipt)
    {
        // The driver can carry forward values from previous commands. Set each payment and VAT total explicitly.
        Driver.Summ1 = receipt.OriginalReceiptId.HasValue ? receipt.CashTotalKopecks / 100m : receipt.CashReceivedKopecks / 100m;
        Driver.Summ2 = 0m;
        Driver.Summ3 = Driver.Summ4 = Driver.Summ5 = Driver.Summ6 = Driver.Summ7 = Driver.Summ8 = 0m;
        Driver.Summ9 = Driver.Summ10 = Driver.Summ11 = Driver.Summ12 = Driver.Summ13 = Driver.Summ14 = Driver.Summ15 = 0m;
        Driver.Summ16 = 0m;
        Driver.RoundingSumm = 0m;
        Driver.TaxValue1 = TaxTotal(receipt, 1);
        Driver.TaxValue2 = TaxTotal(receipt, 2);
        Driver.TaxValue3 = Driver.TaxValue4 = Driver.TaxValue5 = Driver.TaxValue6 = 0m;
        Driver.TaxType = _saleTaxSystem;
        Driver.StringForPrinting = "";
        var highestTax = receipt.Lines.Max(line => PoscenterReceipt.Tax(line.Price));
        if (highestTax >= 7)
        {
            Driver.TaxValue7 = TaxTotal(receipt, 7);
            Driver.TaxValue8 = TaxTotal(receipt, 8);
            Driver.TaxValue9 = Driver.TaxValue10 = 0m;
        }
        if (highestTax == 11)
        {
            Driver.Summ17 = Driver.Summ18 = 0m;
            Driver.TaxValue11 = TaxTotal(receipt, 11);
            Driver.TaxValue12 = 0m;
        }
        int code = highestTax switch
        {
            11 => Driver.FNCloseCheckEx4(),
            >= 7 => Driver.FNCloseCheckEx3(),
            _ => Driver.FNCloseCheckEx()
        };
        Check(code, "Регистрация чека");
        return Driver.DocumentNumber;
    }

    public void CancelReceipt() => Check(Driver.CancelCheck(), "Отмена незавершённого чека");

    public void Dispose()
    {
        try
        {
            Driver.Disconnect();
        }
        catch (COMException)
        {
            // The connection may already have dropped after a command.
        }
        finally
        {
            try
            {
                Marshal.FinalReleaseComObject(_instance);
            }
            finally
            {
                _connectionGate.ReleaseMutex();
                _connectionGate.Dispose();
            }
        }
    }

    private int ResolveTaxSystem()
    {
        Check(Driver.FNGetFiscalizationResult(), "Чтение параметров регистрации ККТ");
        int registered = Driver.TaxType;
        var selected = _configuredTaxSystem ?? registered;
        if (selected is not (1 or 2 or 4 or 16 or 32) || (registered & selected) != selected)
        {
            throw new PoscenterException("Для чека укажите одну из зарегистрированных на ККТ систем налогообложения.");
        }
        return selected;
    }

    private void Check(int code, string operation)
    {
        if (code != 0)
        {
            throw new PoscenterException($"{operation}. Ответ ККТ {code.ToString(CultureInfo.InvariantCulture)}. {Driver.ResultCodeDescription}");
        }
    }

    private DateTimeOffset ReadTime()
    {
        DateTime day = Driver.Date;
        DateTime time = Driver.Time;
        return new DateTimeOffset(day.Date + time.TimeOfDay);
    }

    private static long Kopecks(decimal rubles) => checked((long)(rubles * 100));

    private static decimal TaxTotal(CashReceipt receipt, int tax) =>
        receipt.Lines.Where(line => PoscenterReceipt.Tax(line.Price) == tax).Sum(line => line.VatKopecks) / 100m;
}

internal sealed record PoscenterReceiptPosition(string Name, long QuantityMilli, long PriceKopecks, long TotalKopecks, long VatKopecks, int Tax);

internal static class PoscenterReceipt
{
    public static IEnumerable<ReceiptPosition> Positions(BasketLine line)
    {
        var tax = Tax(line.Price);
        var quantity = line.QuantityMilli;
        var price = RoundKopecks(line.TotalKopecks * 1000m / quantity);
        if (Math.Abs(RoundKopecks(price * (quantity / 1000m)) - line.TotalKopecks) <= 1)
        {
            yield return new ReceiptPosition(line.Product.Name, quantity, price, line.TotalKopecks, line.VatKopecks, tax);
            yield break;
        }

        // A position may override price times quantity by one kopeck. Split a larger rounding difference
        // between two adjacent unit prices while preserving the original quantity, total and VAT.
        var lowerPrice = (long)decimal.Floor(line.TotalKopecks * 1000m / quantity);
        var higherQty = (long)(line.TotalKopecks * 1000m - lowerPrice * (decimal)quantity);
        var lowerQty = quantity - higherQty;
        var lowerTotal = RoundKopecks(lowerPrice * (lowerQty / 1000m));
        var lowerVat = RoundKopecks(line.VatKopecks * (decimal)lowerTotal / line.TotalKopecks);
        yield return new ReceiptPosition(line.Product.Name, lowerQty, lowerPrice, lowerTotal, lowerVat, tax);
        yield return new ReceiptPosition(line.Product.Name, higherQty, lowerPrice + 1, line.TotalKopecks - lowerTotal,
            line.VatKopecks - lowerVat, tax);
    }

    private static long RoundKopecks(decimal amount) => checked((long)Math.Round(amount, 0, MidpointRounding.AwayFromZero));

    public static int Tax(BasketPrice price) => (price.VatTreatment, price.VatRateBasisPoints) switch
    {
        (VatTreatment.WithoutVat, _) => 4,
        (VatTreatment.Rate, 0) => 3,
        (VatTreatment.Rate, 500) => 7,
        (VatTreatment.Rate, 700) => 8,
        (VatTreatment.Rate, 1000) => 2,
        (VatTreatment.Rate, 2000) => 1,
        (VatTreatment.Rate, 2200) => 11,
        _ => throw new PoscenterException("Ставка НДС в чеке недоступна на ККТ ПОСЦЕНТР.")
    };
}

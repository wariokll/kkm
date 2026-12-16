using System.Globalization;
using System.Net;

namespace Retail.Register.Desktop;

internal sealed record FiscalConfiguration(IPAddress? Address, int Port, int? Password, int? TaxSystem)
{
    public bool UsesPoscenter => Address is not null;

    public IFiscalShiftDevice Create(string directory) => Address is { } address
        ? new PoscenterFiscalDevice(Path.Combine(directory, "poscenter-fiscal.db"), address, Port, Password, TaxSystem)
        : new CashFiscalEmulator(Path.Combine(directory, "fiscal-emulator.db"));

    public static FiscalConfiguration Read()
    {
        var driver = Environment.GetEnvironmentVariable("RETAIL_KKT_DRIVER")?.Trim().ToLowerInvariant();
        if (driver is null or "" or "emulator")
        {
            return new FiscalConfiguration(null, 0, null, null);
        }
        if (driver != "poscenter")
        {
            throw new PoscenterException("В RETAIL_KKT_DRIVER укажите poscenter или emulator.");
        }
        if (!IPAddress.TryParse(Environment.GetEnvironmentVariable("RETAIL_KKT_HOST"), out var address))
        {
            throw new PoscenterException("В RETAIL_KKT_HOST укажите IP-адрес ККТ ПОСЦЕНТР.");
        }
        var tax = ReadNumber("RETAIL_KKT_TAX_SYSTEM", 1, 32);
        if (tax is not (null or 1 or 2 or 4 or 16 or 32))
        {
            throw new PoscenterException("В RETAIL_KKT_TAX_SYSTEM укажите код одной из зарегистрированных систем налогообложения.");
        }
        return new FiscalConfiguration(address, ReadNumber("RETAIL_KKT_PORT", 1, 65535) ?? 7778,
            ReadNumber("RETAIL_KKT_PASSWORD", 0, 99_999_999), tax);
    }

    private static int? ReadNumber(string variable, int min, int max)
    {
        return Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } value ? null
            : int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= min && number <= max
                ? number : throw new PoscenterException($"Проверьте значение {variable}.");
    }
}

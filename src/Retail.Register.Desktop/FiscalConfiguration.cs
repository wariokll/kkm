using System.Globalization;
using System.Net;

namespace Retail.Register.Desktop;

internal sealed record FiscalConfiguration(PoscenterConnection? Connection, int? Password, int? TaxSystem)
{
    public bool UsesPoscenter => Connection is not null;
    public bool UsesSerial => Connection?.IsSerial == true;

    public IFiscalShiftDevice Create(string directory) => Connection is { } connection
        ? new PoscenterFiscalDevice(Path.Combine(directory, "poscenter-fiscal.db"), connection, Password, TaxSystem)
        : new CashFiscalEmulator(Path.Combine(directory, "fiscal-emulator.db"));

    public FiscalDeviceStatus ReadSerialStatus() => PoscenterFiscalDevice.ReadSerialStatus(Connection!, Password);

    public static FiscalConfiguration Read(bool statusOnly = false) => Read(Environment.GetEnvironmentVariable, statusOnly);

    internal static FiscalConfiguration Read(Func<string, string?> get, bool statusOnly)
    {
        var driver = get("RETAIL_KKT_DRIVER")?.Trim().ToLowerInvariant();
        if (driver is null or "" or "emulator")
        {
            // A partial hardware profile must never report an emulator status as hardware.
            if (Has("RETAIL_KKT_TRANSPORT") || Has("RETAIL_KKT_HOST") || Has("RETAIL_KKT_PORT")
                || Has("RETAIL_KKT_COM_PORT") || Has("RETAIL_KKT_BAUD_RATE") || Has("RETAIL_KKT_SERIAL_PROTOCOL")
                || Has("RETAIL_KKT_SERIAL_PORT_NUMBERING") || Has("RETAIL_KKT_PASSWORD") || Has("RETAIL_KKT_TAX_SYSTEM"))
            {
                throw new PoscenterException("Заданы параметры физической ККТ. Укажите RETAIL_KKT_DRIVER=poscenter или уберите параметры ККТ для эмулятора.");
            }
            return new FiscalConfiguration(null, null, null);
        }
        if (driver != "poscenter")
        {
            throw new PoscenterException("В RETAIL_KKT_DRIVER укажите poscenter или emulator.");
        }
        var transport = get("RETAIL_KKT_TRANSPORT")?.Trim().ToLowerInvariant();
        PoscenterConnection connection;
        switch (transport)
        {
            case "serial":
                if (!statusOnly)
                {
                    throw new PoscenterException("Последовательное подключение ККТ доступно только для --kkt-status.");
                }
                if (Has("RETAIL_KKT_HOST") || Has("RETAIL_KKT_PORT"))
                {
                    throw new PoscenterException("Для serial уберите RETAIL_KKT_HOST и RETAIL_KKT_PORT.");
                }
                connection = PoscenterConnection.Serial(get("RETAIL_KKT_COM_PORT"), get("RETAIL_KKT_BAUD_RATE"),
                    get("RETAIL_KKT_SERIAL_PROTOCOL"), get("RETAIL_KKT_SERIAL_PORT_NUMBERING"));
                break;
            case null or "" or "tcp":
                if (Has("RETAIL_KKT_COM_PORT") || Has("RETAIL_KKT_BAUD_RATE") || Has("RETAIL_KKT_SERIAL_PROTOCOL")
                    || Has("RETAIL_KKT_SERIAL_PORT_NUMBERING"))
                {
                    throw new PoscenterException("Параметры COM требуют RETAIL_KKT_TRANSPORT=serial.");
                }
                if (!IPAddress.TryParse(get("RETAIL_KKT_HOST"), out var address))
                {
                    throw new PoscenterException("В RETAIL_KKT_HOST укажите IP-адрес ККТ ПОСЦЕНТР.");
                }
                connection = PoscenterConnection.Tcp(address, ReadNumber("RETAIL_KKT_PORT", 1, 65535) ?? 7778);
                break;
            default:
                throw new PoscenterException("В RETAIL_KKT_TRANSPORT укажите tcp или serial.");
        }
        var tax = connection.IsSerial ? null : ReadNumber("RETAIL_KKT_TAX_SYSTEM", 1, 32);
        if (tax is not (null or 1 or 2 or 4 or 16 or 32))
        {
            throw new PoscenterException("В RETAIL_KKT_TAX_SYSTEM укажите код одной из зарегистрированных систем налогообложения.");
        }
        return new FiscalConfiguration(connection, ReadNumber("RETAIL_KKT_PASSWORD", 0, 99_999_999), tax);

        bool Has(string variable) => get(variable) is { Length: > 0 };

        int? ReadNumber(string variable, int min, int max)
        {
            return get(variable) is not { Length: > 0 } value ? null
                : int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= min && number <= max
                    ? number : throw new PoscenterException($"Проверьте значение {variable}.");
        }
    }
}

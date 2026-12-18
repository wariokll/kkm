using System.Globalization;
using System.Net;

namespace Retail.Register;

// POSCenter Driver 5.19 programmer's guide: Connect (pp. 49–50),
// BaudRate (p. 152), ComNumber (p. 157), ConnectionType (p. 158).
internal sealed class PoscenterConnection
{
    private readonly IPAddress? _address;
    private readonly int _port;
    private readonly int _baudCode;
    private readonly int _protocolCode;
    private readonly int _serialDriverPort;

    private PoscenterConnection(IPAddress? address, int port, int baudCode, int protocolCode = 0, int serialDriverPort = 0)
    {
        _address = address;
        _port = port;
        _baudCode = baudCode;
        _protocolCode = protocolCode;
        _serialDriverPort = serialDriverPort;
    }

    internal bool IsSerial => _address is null;

    // Keep the existing TCP mutex identity; a local COM port is unique regardless of baud rate.
    internal string EndpointKey => _address is { } address
        ? $"{address}/{_port}" : "serial/COM" + _port.ToString(CultureInfo.InvariantCulture);

    internal static PoscenterConnection Tcp(IPAddress address, int port)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        return new(address, port, 0);
    }

    internal static PoscenterConnection Serial(string? port, string? baudRate, string? protocol = null,
        string? portNumbering = null)
    {
        if (port is null || port.Length is < 4 or > 6 || !port.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
            || port[3] == '0' || port.AsSpan(3).IndexOfAnyExceptInRange('0', '9') >= 0
            || !int.TryParse(port.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var portNumber)
            || portNumber is < 1 or > 256)
        {
            throw new PoscenterException("В RETAIL_KKT_COM_PORT укажите имя локального порта от COM1 до COM256.");
        }
        var baudCode = baudRate switch
        {
            "2400" => 0, "4800" => 1, "9600" => 2, "19200" => 3,
            "38400" => 4, "57600" => 5, "115200" => 6,
            _ => throw new PoscenterException("В RETAIL_KKT_BAUD_RATE укажите скорость: 2400, 4800, 9600, 19200, 38400, 57600 или 115200.")
        };
        var protocolCode = protocol?.Trim().ToLowerInvariant() switch
        {
            null or "" or "standard" => 0,
            "kkt2" => 1,
            _ => throw new PoscenterException("В RETAIL_KKT_SERIAL_PROTOCOL укажите standard или kkt2.")
        };
        // The 5.19 manual describes zero-based numbering. On the bench the 5.21 x64 driver
        // connected to COM3 only with 3. Pick one verified mapping and never probe alternatives.
        var serialDriverPort = portNumbering?.Trim().ToLowerInvariant() switch
        {
            null or "" or "zero-based" => portNumber - 1,
            "one-based" when portNumber <= 255 => portNumber,
            "one-based" => throw new PoscenterException("В режиме one-based доступны порты COM1–COM255."),
            _ => throw new PoscenterException("В RETAIL_KKT_SERIAL_PORT_NUMBERING укажите zero-based или one-based.")
        };
        return new(null, portNumber, baudCode, protocolCode, serialDriverPort);
    }

    internal int Connect(object instance, int? password)
    {
        dynamic driver = instance;
        if (_address is { } address)
        {
            driver.ConnectionType = 6; // TCP socket
            driver.ProtocolType = 0;
            driver.UseIPAddress = true;
            driver.IPAddress = address.ToString();
            driver.TCPPort = _port;
            driver.Timeout = 3000;
            driver.TCPConnectionTimeout = 3000;
        }
        else
        {
            driver.ConnectionType = 0; // Local serial (including USB VCOM)
            driver.ProtocolType = _protocolCode;
            driver.UseIPAddress = false;
            driver.ComputerName = string.Empty;
            driver.ComNumber = _serialDriverPort;
            driver.BaudRate = _baudCode;
        }
        if (password is { } value)
        {
            driver.Password = value;
        }
        // Applies the properties to this session only. Never save a driver profile, change
        // device exchange parameters, search other ports or fall back to another transport.
        return (int)driver.Connect();
    }
}

using System.Net;
using Xunit;

namespace Retail.Register.Tests;

public sealed class PoscenterConnectionTests
{
    [Theory]
    [InlineData("COM1", "2400", 0, 0)]
    [InlineData("COM2", "4800", 1, 1)]
    [InlineData("COM3", "115200", 2, 6)]
    [InlineData("com5", "9600", 4, 2)]
    [InlineData("COM12", "19200", 11, 3)]
    [InlineData("COM128", "38400", 127, 4)]
    [InlineData("COM256", "57600", 255, 5)]
    public void SerialWritesOnlyLocalPropertiesBeforeConnecting(string port, string baud, int number, int speed)
    {
        var options = PoscenterConnection.Serial(port, baud);
        var fake = new SerialDriver();
        Assert.True(options.IsSerial);
        Assert.Equal(0, options.Connect(fake, 41));
        Assert.Equal((0, 0, false, "", number, speed, 41), Assert.Single(fake.Requests));
    }

    [Theory]
    [InlineData("standard", 0)]
    [InlineData("kkt2", 1)]
    public void SerialProtocolIsExplicitWithoutFallback(string protocol, int code)
    {
        var fake = new SerialDriver { Result = -1 };
        var options = PoscenterConnection.Serial("COM3", "115200", protocol);
        Assert.Equal(-1, options.Connect(fake, null));
        Assert.Equal((0, code, false, "", 2, 6, 73), Assert.Single(fake.Requests));
    }

    [Theory]
    [InlineData("zero-based", 2)]
    [InlineData("one-based", 3)]
    public void SerialPortNumberingIsExplicitWithoutFallback(string numbering, int driverPort)
    {
        var connection = PoscenterConnection.Serial("COM3", "115200", portNumbering: numbering);
        var fake = new SerialDriver { Result = -2 };
        Assert.Equal(-2, connection.Connect(fake, null));
        Assert.Equal((0, 0, false, "", driverPort, 6, 73), Assert.Single(fake.Requests));
        Assert.Equal("serial/COM3", connection.EndpointKey);
    }

    [Fact]
    public void InvalidNumberingAndOneBasedOverflowAreRejectedBeforeDriverCreation()
    {
        Assert.Contains("RETAIL_KKT_SERIAL_PORT_NUMBERING", Assert.Throws<PoscenterException>(() =>
            PoscenterConnection.Serial("COM3", "115200", portNumbering: "auto")).Message);
        Assert.Throws<PoscenterException>(() => PoscenterConnection.Serial("COM256", "115200", portNumbering: "one-based"));
    }

    [Fact]
    public void InvalidSerialProtocolIsRejectedBeforeDriverCreation() => Assert.Contains("RETAIL_KKT_SERIAL_PROTOCOL",
        Assert.Throws<PoscenterException>(() => PoscenterConnection.Serial("COM3", "115200", "auto")).Message);

    [Theory]
    [InlineData(-1)]  // no response
    [InlineData(-18)] // port blocked
    public void MissingOrBusySerialDoesNotRetryOrChangeTransport(int driverError)
    {
        var options = PoscenterConnection.Serial("COM3", "115200");
        var fake = new SerialDriver { Result = driverError };
        Assert.Equal(driverError, options.Connect(fake, null));
        Assert.Equal((0, 0, false, "", 2, 6, 73), Assert.Single(fake.Requests));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("3")]
    [InlineData("COM0")]
    [InlineData("COM03")]
    [InlineData("COM257")]
    [InlineData("COM3\0")]
    [InlineData("COM3 ")]
    [InlineData("\\\\.\\COM3")]
    [InlineData("127.0.0.1")]
    public void SerialRequiresExplicitPort(string? value) => Assert.Contains("RETAIL_KKT_COM_PORT",
        Assert.Throws<PoscenterException>(() => PoscenterConnection.Serial(value, "115200")).Message);

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("6")]
    [InlineData("230400")]
    [InlineData("115200 ")]
    public void SerialRequiresExplicitSupportedBaud(string? value) => Assert.Contains("RETAIL_KKT_BAUD_RATE",
        Assert.Throws<PoscenterException>(() => PoscenterConnection.Serial("COM3", value)).Message);

    [Fact]
    public void EndpointLockDoesNotDependOnSerialCaseOrBaud()
    {
        var same = PoscenterConnection.Serial("COM3", "115200").EndpointKey;
        Assert.Equal(same, PoscenterConnection.Serial("com3", "9600").EndpointKey);
        Assert.Equal(same, PoscenterConnection.Serial("COM3", "115200", "kkt2").EndpointKey);
        Assert.NotEqual(same, PoscenterConnection.Serial("COM4", "115200").EndpointKey);
        Assert.Equal("127.0.0.1/7778", PoscenterConnection.Tcp(IPAddress.Loopback, 7778).EndpointKey);
    }

    [Fact]
    public void TcpRetainsPriorDriverProperties()
    {
        var options = PoscenterConnection.Tcp(IPAddress.Loopback, 7778);
        var fake = new TcpDriver();
        Assert.False(options.IsSerial);
        Assert.Equal(0, options.Connect(fake, null));
        Assert.Equal((6, 0, true, "127.0.0.1", 7778, 3000, 3000), Assert.Single(fake.Requests));
    }

    // Public to the dynamic binder; no driver installation, port, or physical device involved.
    public sealed class SerialDriver
    {
        public int ConnectionType { get; set; } = 6;
        public int ProtocolType { get; set; } = 1;
        public bool UseIPAddress { get; set; } = true;
        public string ComputerName { get; set; } = "stored-profile-host.invalid";
        public int ComNumber { get; set; } = -1;
        public int BaudRate { get; set; } = -1;
        public int Password { get; set; } = 73;
        public int Result { get; init; }
        public List<(int, int, bool, string, int, int, int)> Requests { get; } = [];

        public int Connect()
        {
            Requests.Add((ConnectionType, ProtocolType, UseIPAddress, ComputerName, ComNumber, BaudRate, Password));
            return Result;
        }
    }

    public sealed class TcpDriver
    {
        public int ConnectionType { get; set; }
        public int ProtocolType { get; set; } = 1;
        public bool UseIPAddress { get; set; }
        public string IPAddress { get; set; } = "";
        public int TCPPort { get; set; }
        public int Timeout { get; set; }
        public int TCPConnectionTimeout { get; set; }
        public List<(int, int, bool, string, int, int, int)> Requests { get; } = [];

        public int Connect()
        {
            Requests.Add((ConnectionType, ProtocolType, UseIPAddress, IPAddress, TCPPort, Timeout, TCPConnectionTimeout));
            return 0;
        }
    }
}

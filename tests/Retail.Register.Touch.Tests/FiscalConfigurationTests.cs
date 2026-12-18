using Xunit;

namespace Retail.Register.Desktop;

public sealed class FiscalConfigurationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("tcp")]
    public void EstablishedTcpConfigurationStillWorks(string? transport)
    {
        var config = Parse(transport, "192.0.2.10", "7778", null, null, false);
        Assert.True(config.UsesPoscenter);
        Assert.False(config.UsesSerial);
    }

    [Fact]
    public void SerialNeedsNoHostAndCannotBeUsedFromCashierWindow()
    {
        var config = Parse("serial", null, null, "COM3", "115200", true);
        Assert.True(config.UsesPoscenter);
        Assert.True(config.UsesSerial);
        Assert.Contains("--kkt-status", Assert.Throws<PoscenterException>(() =>
            Parse("serial", null, null, "COM3", "115200", false)).Message);
        Assert.Contains("--kkt-status", Assert.Throws<PoscenterException>(() => config.Create("unused")).Message);
    }

    [Theory]
    [InlineData("serial", "192.0.2.10", null, "COM3", "115200", "RETAIL_KKT_HOST")]
    [InlineData("serial", null, "7778", "COM3", "115200", "RETAIL_KKT_PORT")]
    [InlineData("serial", null, null, null, "115200", "RETAIL_KKT_COM_PORT")]
    [InlineData("serial", null, null, "COM3", null, "RETAIL_KKT_BAUD_RATE")]
    [InlineData(null, "192.0.2.10", null, "COM3", null, "RETAIL_KKT_TRANSPORT")]
    [InlineData("tcp", "192.0.2.10", null, null, "115200", "RETAIL_KKT_TRANSPORT")]
    [InlineData("unknown", null, null, null, null, "RETAIL_KKT_TRANSPORT")]
    public void RejectsMixedIncompleteOrUnknownTransport(string? transport, string? host, string? port,
        string? com, string? baud, string field) => Assert.Contains(field, Assert.Throws<PoscenterException>(() =>
            Parse(transport, host, port, com, baud, true)).Message);

    [Theory]
    [InlineData(null, "RETAIL_KKT_TRANSPORT", "serial")]
    [InlineData(null, "RETAIL_KKT_COM_PORT", "COM3")]
    [InlineData(null, "RETAIL_KKT_HOST", "192.0.2.10")]
    [InlineData("", "RETAIL_KKT_BAUD_RATE", "115200")]
    [InlineData("emulator", "RETAIL_KKT_SERIAL_PROTOCOL", "kkt2")]
    [InlineData("emulator", "RETAIL_KKT_SERIAL_PORT_NUMBERING", "one-based")]
    [InlineData("emulator", "RETAIL_KKT_PORT", "7778")]
    [InlineData("emulator", "RETAIL_KKT_PASSWORD", "17")]
    [InlineData("emulator", "RETAIL_KKT_TAX_SYSTEM", "1")]
    public void HardwareSettingsCannotSilentlyUseEmulator(string? driver, string field, string value)
    {
        foreach (var statusOnly in new[] { false, true })
        {
            var problem = Assert.Throws<PoscenterException>(() => FiscalConfiguration.Read(
                key => key == "RETAIL_KKT_DRIVER" ? driver : key == field ? value : null, statusOnly));
            Assert.Contains("RETAIL_KKT_DRIVER=poscenter", problem.Message);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("emulator")]
    public void EmulatorWithoutHardwareOptionsKeepsExistingBehavior(string? driver)
    {
        var config = FiscalConfiguration.Read(key => key == "RETAIL_KKT_DRIVER" ? driver : null, true);
        Assert.False(config.UsesPoscenter);
        Assert.False(config.UsesSerial);
    }

    [Theory]
    [InlineData("serial", "one-based", true)]
    [InlineData("serial", "invalid-numbering", false)]
    [InlineData("tcp", "one-based", false)]
    public void SerialNumberingIsAcceptedOnlyWithTheCorrectDiagnosticTransport(string transport, string numbering, bool valid)
    {
        FiscalConfiguration Read() => FiscalConfiguration.Read(key => key switch
        {
            "RETAIL_KKT_DRIVER" => "poscenter",
            "RETAIL_KKT_TRANSPORT" => transport,
            "RETAIL_KKT_HOST" => transport == "tcp" ? "192.0.2.10" : null,
            "RETAIL_KKT_COM_PORT" => transport == "serial" ? "COM3" : null,
            "RETAIL_KKT_BAUD_RATE" => transport == "serial" ? "115200" : null,
            "RETAIL_KKT_SERIAL_PORT_NUMBERING" => numbering,
            _ => null
        }, true);
        if (valid)
            Assert.True(Read().UsesSerial);
        else
            Assert.Throws<PoscenterException>(() => Read());
    }

    private static FiscalConfiguration Parse(string? transport, string? host, string? port, string? com, string? baud, bool statusOnly) =>
        FiscalConfiguration.Read(key => key switch
        {
            "RETAIL_KKT_DRIVER" => "poscenter", "RETAIL_KKT_TRANSPORT" => transport,
            "RETAIL_KKT_HOST" => host, "RETAIL_KKT_PORT" => port, "RETAIL_KKT_COM_PORT" => com,
            "RETAIL_KKT_BAUD_RATE" => baud, _ => null
        }, statusOnly);
}

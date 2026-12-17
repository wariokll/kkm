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

    private static FiscalConfiguration Parse(string? transport, string? host, string? port, string? com, string? baud, bool statusOnly) =>
        FiscalConfiguration.Read(key => key switch
        {
            "RETAIL_KKT_DRIVER" => "poscenter", "RETAIL_KKT_TRANSPORT" => transport,
            "RETAIL_KKT_HOST" => host, "RETAIL_KKT_PORT" => port, "RETAIL_KKT_COM_PORT" => com,
            "RETAIL_KKT_BAUD_RATE" => baud, _ => null
        }, statusOnly);
}

using Xunit;

namespace Retail.BackOffice.Tests;

public sealed class ExchangeQueueExportTests
{
    [Theory]
    [InlineData("=1+1", "\"'=1+1\"")]
    [InlineData("  +1+1", "\"'  +1+1\"")]
    [InlineData("\t998", "\"'\t998\"")]
    [InlineData("@cmd", "\"'@cmd\"")]
    [InlineData("-unsafe", "\"'-unsafe\"")]
    [InlineData("text;\"quoted\"\r\nline", "\"text;\"\"quoted\"\"\r\nline\"")]
    [InlineData("0003", "\"0003\"")]
    public void ProtectsFormulaPrefixesAndEscapesCsv(string source, string escaped) =>
        Assert.Equal(escaped, ExchangeQueueExport.Csv(source));
}

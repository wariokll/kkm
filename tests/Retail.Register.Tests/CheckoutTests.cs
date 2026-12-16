using System.Text.Json;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Retail.Register.Tests;

public sealed class CheckoutTests
{
    [Fact]
    public async Task SeededCatalogIsReusableAndKnownBarcodeProducesReceipt()
    {
        var data = Directory.CreateTempSubdirectory("retail-register-");
        try
        {
            var databasePath = Path.Combine(data.FullName, "catalog.db");
            var catalog = new DemoCatalog(databasePath);
            catalog.Initialize();
            catalog.Initialize();
            Assert.Equal(100_000, CountProducts(databasePath));
            Assert.Equal("2000000000015", DemoCatalog.BarcodeFor(1));
            Assert.NotNull(catalog.Find(DemoCatalog.BarcodeFor(100_000)));

            var receipts = Path.Combine(data.FullName, "receipts");
            var checkout = new Checkout(catalog, new FileReceiptPrinter(receipts));
            Assert.Null(await checkout.SellAsync("0000000000000"));
            Assert.Empty(Directory.GetFiles(receipts));

            var receipt = await checkout.SellAsync(" 2000000000015\r\n");
            Assert.NotNull(receipt);
            Assert.Equal(7, receipt.Id.Version);
            Assert.Equal(new Product("2000000000015", "Товар 1", 1001), receipt.Product);
            var path = Assert.Single(Directory.GetFiles(receipts));
            Assert.Equal($"{receipt.Id:N}.json", Path.GetFileName(path));
            Assert.Equal(receipt, JsonSerializer.Deserialize<Receipt>(await File.ReadAllTextAsync(path)));
        }
        finally
        {
            data.Delete(recursive: true);
        }
    }

    private static long CountProducts(string databasePath)
    {
        var settings = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false };
        using var connection = new SqliteConnection(settings.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM product;";
        return (long)command.ExecuteScalar()!;
    }
}


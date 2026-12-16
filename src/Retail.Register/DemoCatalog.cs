using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Retail.Register;

public sealed record Product(string Barcode, string Name, long PriceKopecks);

public sealed class DemoCatalog
{
    public const int ProductCount = 100_000;

    private readonly string _connectionString;

    public DemoCatalog(string databasePath)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            DefaultTimeout = 30,
            Pooling = false
        }.ToString();
    }

    public static string BarcodeFor(int number)
    {
        var digits = string.Create(CultureInfo.InvariantCulture, $"200{number:D9}");
        var sum = 0;
        for (var index = 0; index < digits.Length; index++)
        {
            sum += (digits[index] - '0') * (index % 2 == 0 ? 1 : 3);
        }

        return digits + (char)('0' + (10 - sum % 10) % 10);
    }

    public void Initialize()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS product (
                barcode TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                price_kopecks INTEGER NOT NULL
            ) WITHOUT ROWID;
            """;
        command.ExecuteNonQuery();

        command.CommandText = "SELECT EXISTS(SELECT 1 FROM product);";
        if ((long)command.ExecuteScalar()! == 0)
        {
            connection.CreateFunction<int, string>("demo_barcode", BarcodeFor, isDeterministic: true);
            command.CommandText = """
                WITH RECURSIVE numbers(n) AS (
                    SELECT 1 UNION ALL SELECT n + 1 FROM numbers WHERE n < $count
                )
                INSERT INTO product (barcode, name, price_kopecks)
                SELECT demo_barcode(n), printf('Товар %d', n), 1000 + n % 99000
                FROM numbers;
                """;
            command.Parameters.AddWithValue("$count", ProductCount);
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public Product? Find(string barcode)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name, price_kopecks FROM product WHERE barcode = $barcode;";
        command.Parameters.AddWithValue("$barcode", barcode);
        using var row = command.ExecuteReader();

        return row.Read() ? new Product(barcode, row.GetString(0), row.GetInt64(1)) : null;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}


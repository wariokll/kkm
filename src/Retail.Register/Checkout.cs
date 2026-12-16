using System.Text.Json;

namespace Retail.Register;

public sealed record Receipt(Guid Id, DateTimeOffset CreatedAt, Product Product);

public interface IReceiptPrinter
{
    Task PrintAsync(Receipt receipt, CancellationToken cancellationToken);
}

public sealed class Checkout(DemoCatalog catalog, IReceiptPrinter printer)
{
    public async Task<Receipt?> SellAsync(string scannedBarcode, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var product = catalog.Find(scannedBarcode.Trim());
        if (product is null)
        {
            return null;
        }

        var receipt = new Receipt(Guid.CreateVersion7(), DateTimeOffset.UtcNow, product);
        await printer.PrintAsync(receipt, cancellationToken);
        return receipt;
    }
}

public sealed class FileReceiptPrinter : IReceiptPrinter
{
    private readonly string _receiptDirectory;

    public FileReceiptPrinter(string receiptDirectory)
    {
        _receiptDirectory = Directory.CreateDirectory(receiptDirectory).FullName;
    }

    public async Task PrintAsync(Receipt receipt, CancellationToken cancellationToken)
    {
        var output = Path.Combine(_receiptDirectory, $"{receipt.Id:N}.json");
        var temporary = Path.Combine(_receiptDirectory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, bufferSize: 4096, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, receipt, cancellationToken: cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, output);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}


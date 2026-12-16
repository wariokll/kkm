using System.Globalization;
using Retail.Marking;
using static Retail.Pricing.RegisterLinePricing;

namespace Retail.Register;

public sealed record FiscalMarkedPosition(int Position, string ProductId, string DataMatrix, long TotalKopecks, long VatKopecks,
    string IndustryAuthority, string IndustryDocumentDate, string IndustryDocumentNumber, string IndustryValue);

internal static class FiscalMarking
{
    public static FiscalMarkedPosition[] Positions(CashReceipt receipt)
    {
        var result = new List<FiscalMarkedPosition>();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        var isReturn = receipt.OriginalReceiptId.HasValue;
        var position = 0;
        foreach (var line in receipt.Lines)
        {
            if (line.MarkingCodes is not { Count: > 0 } marks)
            {
                position++;
                continue;
            }
            if (line.QuantityMilli != marks.Count * 1000L || receipt.Marking is null
                || receipt.TerminalOperationId is not null || receipt.BonusCard is not null)
            {
                throw new InvalidDataException("The marked fiscal receipt does not match its authorized packages.");
            }

            for (var index = 0; index < marks.Count; index++)
            {
                var mark = marks[index];
                if (!MarkingDataMatrix.TryGetGtin(mark.Code, out _) || !identities.Add(MarkingDataMatrix.Identity(mark.Code))
                    || !Guid.TryParse(mark.RequestId, out var request) || request == Guid.Empty || mark.ProductGroup <= 0
                    || mark.CheckedAtUnixMilliseconds <= 0)
                {
                    throw new InvalidDataException("A fiscal position is missing its marking check or repeats a code.");
                }

                var total = PackageShare(line.TotalKopecks, marks.Count, index);
                var vat = PackageShare(line.VatKopecks, marks.Count, index);
                var value = isReturn ? "" : string.Create(CultureInfo.InvariantCulture, $"UUID={request:D}&Time={mark.CheckedAtUnixMilliseconds}");
                result.Add(new FiscalMarkedPosition(++position, line.Product.Id, mark.Code, total, vat,
                    isReturn ? "" : "030", isReturn ? "" : "21.11.2023", isReturn ? "" : "1944", value));
            }
        }

        if (receipt.Marking is not null && result.Count == 0)
        {
            throw new InvalidDataException("A marked fiscal receipt must include marking codes.");
        }
        return result.ToArray();
    }
}

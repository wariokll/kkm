namespace Retail.Marking;

internal static class MarkingDataMatrix
{
    public static bool TryGetGtin(string scan, out string gtin)
    {
        gtin = "";
        if (scan.Length is < 19 or > 512
            || !scan.StartsWith("01", StringComparison.Ordinal)
            || scan.AsSpan(2, 14).IndexOfAnyExceptInRange('0', '9') >= 0
            || !scan.AsSpan(16, 2).SequenceEqual("21")
            || scan[18] == '\u001d'
            || scan.Any(symbol => symbol is not ('\u001d' or (>= ' ' and <= '~'))))
        {
            return false;
        }

        gtin = scan.Substring(2, 14);
        return true;
    }

    public static string Identity(string scan)
    {
        var separator = scan.IndexOf('\u001d');
        return separator < 0 ? scan : scan[..separator];
    }

    public static bool MatchesGtin(string barcode, string gtin) =>
        barcode.Length is 8 or 12 or 13 or 14 && barcode.PadLeft(14, '0') == gtin;
}

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.VisualBasic.FileIO;

namespace Retail.BackOffice;

// One non-regulated lot per document. Source identifiers are text, including leading zeroes.
internal sealed record OpeningLot(string Product, string Name, string Barcode, string Unit,
    string Lot, long QuantityMilli, long UnitCostKopecks, string Expiry, string Control);

internal sealed record OpeningPackage(int Version, Guid NamespaceId, string Source, Guid Warehouse, OpeningLot[] Lots)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Strict)
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal const string Header = "Артикул;Номенклатура;Штрихкод;Единица;Партия;Количество;Себестоимость;ГоденДо;Контроль";
    internal static OpeningPackage FromCsv(string path, Guid ns, string source, Guid warehouse)
    {
        using var parser = new TextFieldParser(path, new UTF8Encoding(false, true), true)
        {
            TrimWhiteSpace = false, HasFieldsEnclosedInQuotes = true
        };
        parser.SetDelimiters(";");
        if (parser.ReadFields()?.SequenceEqual(Header.Split(';')) != true)
            throw new InvalidDataException($"Ожидался заголовок: {Header}");

        var lots = new List<OpeningLot>();
        while (!parser.EndOfData)
        {
            var number = parser.LineNumber;
            var cells = parser.ReadFields();
            if (cells?.Length != 9) throw new InvalidDataException($"Строка {number}: нужны 9 столбцов.");
            long Scale(string raw, int places, string field)
            {
                var value = raw.Replace(',', '.');
                if (!decimal.TryParse(value, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture, out var result) ||
                    value.Contains('.') && value.Length - value.IndexOf('.') - 1 > places ||
                    Math.Abs(result) > 1_000_000_000_000)
                    throw new InvalidDataException($"Строка {number}: {field}, до {places} знаков без округления.");
                return (long)(result * (places == 3 ? 1000 : 100));
            }

            lots.Add(new(cells[0], cells[1], cells[2], cells[3], cells[4],
                Scale(cells[5], 3, "количество"), Scale(cells[6], 2, "себестоимость"), cells[7], cells[8]));
        }
        return new(1, ns, source, warehouse, lots.ToArray());
    }

    // Preserve the timestamp of the source namespace; hash the remaining UUIDv7 payload.
    // Key encoding is a JSON array, not a joined string susceptible to separator collisions.
    internal string Key(params string[] fields)
    {
        var digest = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { NamespaceId.ToString(), Source }.Concat(fields).ToArray()));
        NamespaceId.ToByteArray(bigEndian: true).AsSpan(0, 6).CopyTo(digest);
        digest[6] = (byte)(0x70 | (digest[6] & 15));
        digest[8] = (byte)(0x80 | (digest[8] & 63));
        return new Guid(digest.AsSpan(0, 16), bigEndian: true).ToString();
    }

    internal string Receipt(OpeningLot lot) => Key("receipt", Warehouse.ToString(), lot.Product, lot.Lot);

    internal IEnumerable<string> Errors()
    {
        static bool Invalid(string? s, int max) => string.IsNullOrWhiteSpace(s) || s.Length > max ||
            s.Trim() != s || s.Any(char.IsControl);
        if (Version != 1) yield return "Ожидается пакет версии 1.";
        if (NamespaceId.Version != 7 || Warehouse.Version != 7) yield return "Источник и склад: нужны UUIDv7.";
        if (Invalid(Source, 80)) yield return "Укажите систему-источник (до 80 символов).";
        if (Lots is not { Length: > 0 }) { yield return "Нет строк."; yield break; }

        var identities = new HashSet<(string, string)>();
        var products = new Dictionary<string, (string, string, string)>();
        var codes = new Dictionary<string, string>();
        for (var i = 0; i < Lots.Length; i++)
        {
            var lot = Lots[i];
            var prefix = $"Позиция {i + 1}: ";
            if (lot is null || Invalid(lot.Product, 160) || Invalid(lot.Name, 200) || Invalid(lot.Lot, 160))
            {
                yield return prefix + "проверьте артикул, название, партию и лишние пробелы.";
                continue;
            }

            if (lot.Control != "обычный") yield return prefix + "для ЕГАИС и маркировки нужен отдельный канал приёмки.";
            if (lot.Unit is not ("шт" or "кг") || lot.Unit == "шт" && lot.QuantityMilli % 1000 != 0)
                yield return prefix + "укажите шт (целое количество) или кг.";
            if (lot.QuantityMilli is <= 0 or > 1_000_000_000_000)
                yield return prefix + "нужен положительный остаток партии до 1 млрд единиц.";
            if (lot.UnitCostKopecks is < 0 or > 1_000_000_000_000)
                yield return prefix + "себестоимость вне диапазона 0–10 млрд руб.";
            if (lot.Expiry != "" && (!DateOnly.TryParseExact(lot.Expiry, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
                date == DateOnly.MinValue || date == DateOnly.MaxValue))
                yield return prefix + "срок годности должен быть гггг-мм-дд или пустым.";
            if (!identities.Add((lot.Product, lot.Lot))) yield return prefix + "повтор артикула и партии.";
            var identity = (lot.Name, lot.Barcode, lot.Unit);
            if (!products.TryAdd(lot.Product, identity) && products[lot.Product] != identity)
                yield return prefix + "одному артикулу соответствуют разные карточки.";
            if (lot.Barcode == "") continue;
            if (lot.Barcode is not { Length: 8 or 12 or 13 or 14 } || !lot.Barcode.All(char.IsAsciiDigit))
                yield return prefix + "штрихкод должен содержать 8, 12, 13 или 14 цифр.";
            else if (!codes.TryAdd(lot.Barcode, lot.Product) && codes[lot.Barcode] != lot.Product)
                yield return prefix + "штрихкод принадлежит разным артикулам. Уточните соответствие.";
        }
    }
}

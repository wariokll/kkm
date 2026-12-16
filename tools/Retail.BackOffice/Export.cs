using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Retail.BackOffice;

internal static class Export
{
    private const string MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    internal static void Write(string output, Sheet[] sheets)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
        if (Directory.Exists(path) || File.Exists(path)) throw new IOException("Укажите новый каталог.");
        var temp = Directory.CreateDirectory(path + "." + Guid.NewGuid().ToString("N"));
        try
        {
            using (var zip = ZipFile.Open(Path.Combine(temp.FullName, "Отчёты.xlsx"), ZipArchiveMode.Create))
            {
                void Save(string name, string content)
                {
                    using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                    writer.Write(content);
                }
                var numbers = Enumerable.Range(1, sheets.Length);
                Save("[Content_Types].xml", """
                    <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                      <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                      <Default Extension="xml" ContentType="application/xml"/>
                      <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                      <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
                    """ + string.Concat(numbers.Select(n => $"<Override PartName=\"/xl/worksheets/s{n}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>")) + "</Types>");
                const string rels = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">";
                Save("_rels/.rels", rels + $"<Relationship Id=\"r1\" Type=\"{Rel}/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
                Save("xl/_rels/workbook.xml.rels", rels + $"<Relationship Id=\"styles\" Type=\"{Rel}/styles\" Target=\"styles.xml\"/>"
                    + string.Concat(numbers.Select(n =>
                        $"<Relationship Id=\"r{n}\" Type=\"{Rel}/worksheet\" Target=\"worksheets/s{n}.xml\"/>")) + "</Relationships>");
                Save("xl/workbook.xml", $"<workbook xmlns=\"{MainNs}\" xmlns:r=\"{Rel}\"><bookViews><workbookView/></bookViews><sheets>" +
                    string.Concat(numbers.Select(n => $"<sheet name=\"{System.Security.SecurityElement.Escape(sheets[n-1].Name)}\" sheetId=\"{n}\" r:id=\"r{n}\"/>")) + "</sheets></workbook>");
                Save("xl/styles.xml", Styles);
                foreach (var number in numbers)
                {
                    var sheet = sheets[number-1];
                    if (sheet.Rows.Count >= 1_048_576 || sheet.Header.Length is < 1 or > 16_384)
                        throw new InvalidDataException("Сократите период: превышен размер листа Excel.");
                    using var csv = new StreamWriter(Path.Combine(temp.FullName, sheet.Name + ".csv"), false, new UTF8Encoding(true));
                    using var xml = XmlWriter.Create(zip.CreateEntry($"xl/worksheets/s{number}.xml").Open(),
                        new XmlWriterSettings { CloseOutput = true, Encoding = new UTF8Encoding(false) });
                    WriteSheet(sheet, csv, xml);
                }
            }
            Directory.Move(temp.FullName, path);
        }
        catch
        {
            temp.Delete(true);
            throw;
        }
    }

    private static void WriteSheet(Sheet sheet, TextWriter csv, XmlWriter xml)
    {
        xml.WriteStartElement("worksheet", MainNs);
        xml.WriteRaw("<sheetViews><sheetView workbookViewId=\"0\"><pane ySplit=\"1\" topLeftCell=\"A2\" state=\"frozen\"/></sheetView></sheetViews>");
        xml.WriteStartElement("cols", MainNs);
        for (var index = 0; index < sheet.Header.Length; index++)
        {
            var width = Math.Clamp(Math.Max(sheet.Header[index].Length + 3,
                sheet.Rows.Take(120).Select(row => Format(row[index]).Length + 2).DefaultIfEmpty().Max()), 12, 72);
            xml.WriteRaw($"<col min=\"{index + 1}\" max=\"{index + 1}\" width=\"{width}\" customWidth=\"1\"/>");
        }
        xml.WriteEndElement();
        xml.WriteStartElement("sheetData", MainNs);
        var rowNumber = 0;
        var columns = Enumerable.Range(1, sheet.Header.Length).Select(Column).ToArray();
        foreach (var row in sheet.Rows.Prepend(sheet.Header))
        {
            rowNumber++;
            xml.WriteStartElement("row", MainNs);
            xml.WriteAttributeString("r", rowNumber.ToString(CultureInfo.InvariantCulture));
            csv.WriteLine(string.Join(';', row.Select(Csv)));
            for (var index = 0; index < row.Length; index++)
            {
                var value = row[index];
                xml.WriteStartElement("c", MainNs);
                xml.WriteAttributeString("r", $"{columns[index]}{rowNumber.ToString(CultureInfo.InvariantCulture)}");
                if (value is not (null or DBNull))
                {
                    var text = Format(value);
                    if (rowNumber == 1) xml.WriteAttributeString("s", "1");
                    if (rowNumber > 1 && TryExcelDate(value, out var serial, out var style))
                    {
                        xml.WriteAttributeString("s", style);
                        xml.WriteElementString("v", MainNs, serial);
                    }
                    else if (IsNumber(value) && text.Count(char.IsAsciiDigit) <= 15)
                    {
                        if (rowNumber > 1 && sheet.Header[index].EndsWith('₽')) xml.WriteAttributeString("s", "4");
                        xml.WriteElementString("v", MainNs, text);
                    }
                    else
                    {
                        xml.WriteAttributeString("t","inlineStr");
                        xml.WriteStartElement("is", MainNs);
                        xml.WriteStartElement("t", MainNs);
                        xml.WriteAttributeString("xml","space","http://www.w3.org/XML/1998/namespace","preserve");
                        xml.WriteString(SafeExcelText(text));
                        xml.WriteEndElement();
                        xml.WriteEndElement();
                    }
                }
                xml.WriteEndElement();
            }
            xml.WriteEndElement();
        }
        xml.WriteEndElement();
        xml.WriteRaw($"<autoFilter ref=\"A1:{columns[^1]}{rowNumber}\"/>");
        xml.WriteEndElement();
    }

    private const string Styles = """
        <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
          <numFmts count="3">
            <numFmt numFmtId="164" formatCode="yyyy-mm-dd"/>
            <numFmt numFmtId="165" formatCode="yyyy-mm-dd hh:mm:ss"/>
            <numFmt numFmtId="166" formatCode="0.00###"/>
          </numFmts>
          <fonts count="2">
            <font><sz val="11"/><name val="Calibri"/></font>
            <font><b/><color rgb="FFFFFFFF"/><sz val="11"/><name val="Calibri"/></font>
          </fonts>
          <fills count="3">
            <fill><patternFill patternType="none"/></fill>
            <fill><patternFill patternType="gray125"/></fill>
            <fill><patternFill patternType="solid"><fgColor rgb="FF245361"/><bgColor indexed="64"/></patternFill></fill>
          </fills>
          <borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders>
          <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
          <cellXfs count="5">
            <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
            <xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1"/>
            <xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
            <xf numFmtId="165" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
            <xf numFmtId="166" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
          </cellXfs>
          <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
        </styleSheet>
        """;

    private static string Column(int position)
    {
        var result = "";
        while (position > 0)
        {
            position--;
            result = (char)('A' + position % 26) + result;
            position /= 26;
        }
        return result;
    }

    private static bool TryExcelDate(object value, out string serial, out string style)
    {
        // Use the ordinary 1900 calendar for modern dates; preserve old values as ISO text.
        var instant = value is DateOnly date ? date.ToDateTime(TimeOnly.MinValue)
            : value is DateTime time ? time.ToUniversalTime() : DateTime.MinValue;
        if (instant < new DateTime(1900, 3, 1))
        {
            serial = style = "";
            return false;
        }
        style = value is DateOnly ? "2" : "3";
        serial = instant.ToOADate().ToString("R", CultureInfo.InvariantCulture);
        return true;
    }

    private static string SafeExcelText(string value)
    {
        // XML forbids some control characters and Excel caps one cell at 32,767 UTF-16 codes.
        if (value.Length <= 32767)
        {
            try { return XmlConvert.VerifyXmlChars(value); }
            catch (XmlException) { }
        }
        var result = new StringBuilder(Math.Min(value.Length,32767));
        foreach (var rune in value.EnumerateRunes())
        {
            if (result.Length + rune.Utf16SequenceLength > 32766) return result.Append('…').ToString();
            if (rune.IsBmp && !XmlConvert.IsXmlChar((char)rune.Value)) result.Append('�');
            else result.Append(rune.ToString());
        }
        return result.ToString();
    }

    private static bool IsNumber(object? value) => value is int or long or decimal;
    private static string Format(object? value) => value switch
    {
        DateTime instant => instant.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        decimal money => money.ToString("G29", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
    };

    internal static string Csv(object? value)
    {
        var text = Format(value);
        if (IsNumber(value)) return text.Replace('.', ',');
        if (text.TrimStart().FirstOrDefault() is '=' or '@' or '+' or '-' || text.FirstOrDefault() is '\t' or '\r' or '\n')
            text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}

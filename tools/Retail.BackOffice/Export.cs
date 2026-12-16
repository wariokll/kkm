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
                    """ + string.Concat(numbers.Select(n => $"<Override PartName=\"/xl/worksheets/s{n}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>")) + "</Types>");
                const string rels = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">";
                Save("_rels/.rels", rels + $"<Relationship Id=\"r1\" Type=\"{Rel}/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
                Save("xl/_rels/workbook.xml.rels", rels + string.Concat(numbers.Select(n =>
                    $"<Relationship Id=\"r{n}\" Type=\"{Rel}/worksheet\" Target=\"worksheets/s{n}.xml\"/>")) + "</Relationships>");
                Save("xl/workbook.xml", $"<workbook xmlns=\"{MainNs}\" xmlns:r=\"{Rel}\"><sheets>" +
                    string.Concat(numbers.Select(n => $"<sheet name=\"{System.Security.SecurityElement.Escape(sheets[n-1].Name)}\" sheetId=\"{n}\" r:id=\"r{n}\"/>")) + "</sheets></workbook>");

                foreach (var number in numbers)
                {
                    var sheet = sheets[number-1];
                    if (sheet.Rows.Count >= 1_048_576) throw new InvalidDataException("Сократите период: превышен размер листа Excel.");
                    using var csv = new StreamWriter(Path.Combine(temp.FullName, sheet.Name + ".csv"), false, new UTF8Encoding(true));
                    using var xml = XmlWriter.Create(zip.CreateEntry($"xl/worksheets/s{number}.xml").Open(),
                        new XmlWriterSettings { CloseOutput = true, Encoding = new UTF8Encoding(false) });
                    xml.WriteStartElement("worksheet", MainNs);
                    xml.WriteRaw("<sheetViews><sheetView workbookViewId=\"0\"><pane ySplit=\"1\" topLeftCell=\"A2\" state=\"frozen\"/></sheetView></sheetViews>");
                    xml.WriteRaw($"<cols><col min=\"1\" max=\"{sheet.Header.Length}\" width=\"25\" customWidth=\"1\"/></cols>");
                    xml.WriteStartElement("sheetData", MainNs);
                    foreach (var row in sheet.Rows.Prepend(sheet.Header))
                    {
                        xml.WriteStartElement("row", MainNs);
                        csv.WriteLine(string.Join(';', row.Select(Csv)));
                        foreach (var value in row)
                        {
                            xml.WriteStartElement("c", MainNs);
                            var text = Format(value);
                            if (value is not (null or DBNull))
                            {
                                if (IsNumber(value) && text.Count(char.IsAsciiDigit) <= 15)
                                    xml.WriteElementString("v", MainNs, text);
                                else
                                {
                                    xml.WriteAttributeString("t","inlineStr");
                                    xml.WriteStartElement("is", MainNs);
                                    xml.WriteElementString("t", MainNs, text);
                                    xml.WriteEndElement();
                                }
                            }
                            xml.WriteEndElement();
                        }
                        xml.WriteEndElement();
                    }
                    xml.WriteEndElement();
                    xml.WriteRaw($"<autoFilter ref=\"A1:{(char)('A'+sheet.Header.Length-1)}{sheet.Rows.Count+1}\"/>");
                    xml.WriteEndElement();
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

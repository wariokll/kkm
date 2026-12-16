using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Retail.Server.Integrations.Egais;

internal sealed record UtmRegisterRow(string Form2, string AlcoholCode, string Quantity);
internal sealed record UtmRegisterReply(string ReportedAt, DateTime ReportedAtUtc, IReadOnlyList<UtmRegisterRow> Rows);

internal static class UtmRegisterXml
{
    private const int MaxCharacters = 4 * 1024 * 1024;
    private static readonly XNamespace Envelope = "http://fsrar.ru/WEGAIS/WB_DOC_SINGLE_01";
    private static readonly XNamespace Register = "http://fsrar.ru/WEGAIS/ReplyRests_v2";
    private static readonly XNamespace Product = "http://fsrar.ru/WEGAIS/ProductRef_v2";
    private static readonly XNamespace Ticket = "http://fsrar.ru/WEGAIS/Ticket";

    public static byte[] WriteRequest(string participant) => Encoding.UTF8.GetBytes(new XElement(Envelope + "Documents",
        new XAttribute(XNamespace.Xmlns + "ns", Envelope), new XAttribute("Version", "1.0"),
        new XElement(Envelope + "Owner", new XElement(Envelope + "FSRAR_ID", participant)),
        new XElement(Envelope + "Document", new XElement(Envelope + "QueryRests_v2"))).ToString(SaveOptions.DisableFormatting));

    public static UtmRegisterReply? ReadReply(byte[] payload, UtmConnection source)
    {
        var root = UtmDocuments.ReadXml(payload, MaxCharacters);
        if (!BelongsTo(root, source))
        {
            return null;
        }
        var document = One(One(root, Envelope + "Document"), Envelope + "ReplyRests_v2");
        var reportedAt = One(document, Register + "RestsDate").Value.Trim();
        if (reportedAt.Length is < 19 or > 40 || reportedAt[10] != 'T')
        {
            throw new InvalidDataException();
        }
        var date = XmlConvert.ToDateTime(reportedAt, XmlDateTimeSerializationMode.RoundtripKind);
        if (date.Kind == DateTimeKind.Unspecified && source.RegisterTimeZone.IsInvalidTime(date))
        {
            throw new InvalidDataException();
        }
        var utc = date.Kind == DateTimeKind.Unspecified ? TimeZoneInfo.ConvertTimeToUtc(date, source.RegisterTimeZone) : date.ToUniversalTime();
        var products = One(document, Register + "Products");
        var seen = new HashSet<(string Form2, string AlcoholCode)>();
        var rows = new List<UtmRegisterRow>();
        foreach (var position in products.Elements())
        {
            if (position.Name != Register + "StockPosition")
            {
                throw new InvalidDataException();
            }
            var form2 = One(position, Register + "InformF2RegId").Value.Trim();
            var code = One(One(position, Register + "Product"), Product + "AlcCode").Value.Trim();
            var quantity = One(position, Register + "Quantity").Value.Trim();
            if (form2.Length is 0 or > 80 || code.Length is 0 or > 20 || !code.All(char.IsAsciiDigit)
                || quantity.Length is 0 or > 28
                || !decimal.TryParse(quantity, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _)
                || !seen.Add((form2, code)))
            {
                throw new InvalidDataException();
            }
            rows.Add(new UtmRegisterRow(form2, code, quantity));
        }
        return new UtmRegisterReply(reportedAt, utc, rows);
    }

    public static bool IsRejection(byte[] payload, UtmConnection source, Guid replyId)
    {
        var root = UtmDocuments.ReadXml(payload, MaxCharacters);
        var ticket = root.Element(Envelope + "Document")?.Element(Envelope + "Ticket");
        var transport = ticket?.Element(Ticket + "TransportId")?.Value.Trim();
        return BelongsTo(root, source) && (string.IsNullOrEmpty(transport) || UtmWaybillAct.ParseGuid(transport) == replyId)
            && ticket?.Element(Ticket + "DocType")?.Value.Trim() == "QueryRests_v2"
            && ticket.Element(Ticket + "Result")?.Element(Ticket + "Conclusion")?.Value.Trim() == "Rejected";
    }

    private static bool BelongsTo(XElement root, UtmConnection source) =>
        root.Name == Envelope + "Documents"
        && root.Element(Envelope + "Owner")?.Element(Envelope + "FSRAR_ID")?.Value.Trim() == source.ParticipantId;

    private static XElement One(XElement parent, XName name) =>
        parent.Elements(name).Take(2).ToArray() is [var element] ? element : throw new InvalidDataException();
}

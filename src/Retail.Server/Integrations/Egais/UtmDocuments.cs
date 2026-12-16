using System.Globalization;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using Google.Protobuf;
using Retail.Egais.V1;

namespace Retail.Server.Integrations.Egais;

internal enum UtmDocumentKind
{
    Waybill = 1,
    Registration = 2,
    Ticket = 3,
    SupplierReply = 4,
    RegisterReply = 5
}

internal sealed record UtmLink(UtmDocumentKind Kind, string Path, string FileId, Guid? ReplyId);
internal sealed record UtmDocument(UtmDocumentKind Kind, string TransportId, string MatchKey, byte[] Payload,
    byte[] Digest, byte[] Projection, string ErrorCode);

internal static class UtmDocuments
{
    private const string NamespacePrefix = "http://fsrar.ru/WEGAIS/";
    private static readonly XNamespace Envelope = NamespacePrefix + "WB_DOC_SINGLE_01";
    private static readonly XNamespace Waybill = NamespacePrefix + "TTNSingle_v4";
    private static readonly XNamespace Client = NamespacePrefix + "ClientRef_v2";
    private static readonly XNamespace Product = NamespacePrefix + "ProductRef_v2";

    public static XElement ReadXml(byte[] bytes, long maxCharacters)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = maxCharacters
        });
        return XElement.Load(reader);
    }

    public static UtmLink? ReadLink(XElement link)
    {
        var value = link.Value.Trim();
        string path;
        if (value.StartsWith('/') && !value.StartsWith("//", StringComparison.Ordinal))
        {
            path = value;
        }
        else if (Uri.TryCreate(value, UriKind.Absolute, out var address) && address.Scheme is "http" or "https"
            && address.Query.Length == 0 && address.Fragment.Length == 0)
        {
            path = address.AbsolutePath;
        }
        else
        {
            return null;
        }

        var parts = path.Split('/');
        if (parts.Length != 5 || parts[0].Length != 0 || !parts[1].Equals("opt", StringComparison.OrdinalIgnoreCase)
            || !parts[2].Equals("out", StringComparison.OrdinalIgnoreCase)
            || parts[4].Length is 0 or > 20 || !parts[4].All(char.IsAsciiDigit))
        {
            return null;
        }
        UtmDocumentKind kind;
        if (parts[3].Equals("WayBill_v4", StringComparison.OrdinalIgnoreCase))
        {
            kind = UtmDocumentKind.Waybill;
        }
        else if (parts[3].Equals("FORMF2REGINFO", StringComparison.OrdinalIgnoreCase)
            || parts[3].Equals("FORM2REGINFO", StringComparison.OrdinalIgnoreCase))
        {
            kind = UtmDocumentKind.Registration;
        }
        else if (parts[3].Equals("Ticket", StringComparison.OrdinalIgnoreCase))
        {
            kind = UtmDocumentKind.Ticket;
        }
        else if (parts[3].Equals("WayBillTicket", StringComparison.OrdinalIgnoreCase))
        {
            kind = UtmDocumentKind.SupplierReply;
        }
        else if (parts[3].Equals("ReplyRests_v2", StringComparison.OrdinalIgnoreCase))
        {
            kind = UtmDocumentKind.RegisterReply;
        }
        else
        {
            return null;
        }
        var file = (string?)link.Attribute("fileId") ?? "";
        return new UtmLink(kind, $"opt/out/{parts[3]}/{parts[4]}", IntegrationService.IsCode(file) ? file : "",
            UtmWaybillAct.ParseGuid((string?)link.Attribute("replyId")));
    }

    public static Dictionary<string, HashSet<string>> ReadWaybillMarks(byte[] bytes) =>
        ReadWaybillMarkLists(bytes).ToDictionary(line => line.Key, line => line.Value.ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);

    public static Dictionary<string, string[]> ReadWaybillMarkLists(byte[] bytes)
    {
        var original = ReadXml(bytes, 4_194_304);
        var body = One(One(original, Envelope + "Document"), Envelope + "WayBill_v4");
        return One(body, Waybill + "Content").Elements(Waybill + "Position").ToDictionary(
            position => Read(position, Waybill + "Identity", 80),
            position => position.Elements(Waybill + "InformF2").Descendants()
                .Where(element => element.Name.LocalName == "amc"
                    && (element.Name.NamespaceName == NamespacePrefix + "CommonV3" || element.Name.NamespaceName == NamespacePrefix + "CommonV4"))
                .Select(element => element.Value.Trim()).ToArray(), StringComparer.Ordinal);
    }

    public static UtmDocument Parse(UtmLink link, byte[] bytes, string participantId)
    {
        var digest = SHA256.HashData(bytes);
        var transport = link.FileId.Length == 0 ? $"sha256:{Convert.ToHexStringLower(digest)}" : $"file:{link.FileId}";
        try
        {
            var root = ReadXml(bytes, 4_194_304);
            if (root.Name != Envelope + "Documents")
            {
                throw new InvalidDataException();
            }
            var document = One(root, Envelope + "Document");
            var (key, projection) = link.Kind == UtmDocumentKind.Waybill ? ParseWaybill(document, participantId)
                : ParseRegistration(document, participantId);
            return new UtmDocument(link.Kind, transport, key, bytes, digest, projection.ToByteArray(), "");
        }
        catch (Exception problem) when (problem is InvalidDataException or XmlException)
        {
            return new UtmDocument(link.Kind, transport, "", bytes, digest, [], "invalid-document");
        }
    }

    private static (string Key, IMessage Projection) ParseWaybill(XElement envelope, string participantId)
    {
        var body = One(envelope, Envelope + "WayBill_v4");
        var header = One(body, Waybill + "Header");
        var key = Match(header, Waybill, Read(body, Waybill + "Identity", 80, required: false),
            "NUMBER", "Date", participantId);
        var waybill = new EgaisWaybill
        {
            Summary = new EgaisWaybillSummary
            {
                SenderId = key.Sender, SenderName = Read(ReadParty(header, Waybill + "Shipper"), Client + "FullName", 512, required: false),
                RecipientId = key.Recipient, SenderIdentity = key.Identity, Number = key.Number, Date = key.Date
            }
        };
        var positions = One(body, Waybill + "Content").Elements(Waybill + "Position").Take(1001).ToArray();
        if (positions.Length is 0 or > 1000)
        {
            throw new InvalidDataException();
        }

        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var position in positions)
        {
            var identity = Read(position, Waybill + "Identity", 80);
            if (!identities.Add(identity))
            {
                throw new InvalidDataException();
            }
            var product = One(position, Waybill + "Product");
            var form = position.Element(Waybill + "InformF2")?.Elements()
                .FirstOrDefault(element => element.Name.LocalName == "F2RegId");
            var code = Read(product, Product + "AlcCode", 40);
            if (!code.All(char.IsAsciiDigit))
            {
                throw new InvalidDataException();
            }
            waybill.Lines.Add(new EgaisWaybillLine
            {
                Identity = identity, AlcoholCode = code, ProductName = Read(product, Product + "FullName", 512),
                Quantity = ReadDecimal(position, Waybill + "Quantity", positive: true, required: true),
                UnitPrice = ReadDecimal(position, Waybill + "Price", positive: false, required: false),
                UnitType = Read(product, Product + "UnitType", 32, required: false),
                PreviousForm2 = form is null ? "" : CheckedText(form, 80)
            });
        }
        waybill.Summary.LineCount = waybill.Lines.Count;
        return (key.Id, waybill);
    }

    private static (string Key, IMessage Projection) ParseRegistration(XElement envelope, string participantId)
    {
        var body = One(envelope, Envelope + "TTNInformF2Reg");
        var headers = body.Elements().Where(element => element.Name.LocalName == "Header").Take(2).ToArray();
        var header = headers is [var value] ? value : throw new InvalidDataException();
        var names = header.Name.Namespace;
        if (!names.NamespaceName.StartsWith(NamespacePrefix, StringComparison.Ordinal))
        {
            throw new InvalidDataException();
        }

        var key = Match(header, names, Read(header, names + "Identity", 80, required: false), "WBNUMBER", "WBDate", participantId);
        var registration = new EgaisRegistration { Id = Read(header, names + "WBRegId", 80) };
        var positions = One(body, names + "Content").Elements(names + "Position").Take(1001).ToArray();
        if (positions.Length is 0 or > 1000)
        {
            throw new InvalidDataException();
        }
        foreach (var position in positions)
        {
            var identity = Read(position, names + "Identity", 80);
            if (!registration.Form2ByLine.TryAdd(identity, Read(position, names + "InformF2RegId", 80)))
            {
                throw new InvalidDataException();
            }
        }
        return (key.Id, registration);
    }

    private static MatchKey Match(XElement header, XNamespace names, string identity, string numberField, string dateField,
        string participantId)
    {
        var shipper = Read(ReadParty(header, names + "Shipper"), Client + "ClientRegId", 20);
        var recipient = Read(ReadParty(header, names + "Consignee"), Client + "ClientRegId", 20);
        var date = Read(header, names + dateField, 10);
        if (!UtmConnections.IsParticipantId(shipper) || recipient != participantId
            || !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            throw new InvalidDataException();
        }
        return new MatchKey(shipper, recipient, identity, Read(header, names + numberField, 80), date);
    }

    private static XElement ReadParty(XElement parent, XName name)
    {
        var participants = One(parent, name).Elements().Take(2).ToArray();
        return participants is [var party] && party.Name.Namespace == Client ? party : throw new InvalidDataException();
    }

    private static string ReadDecimal(XElement parent, XName name, bool positive, bool required)
    {
        var value = Read(parent, name, 32, required);
        if (!required && value.Length == 0)
        {
            return value;
        }
        if (!decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
            || number < 0 || positive && number == 0)
        {
            throw new InvalidDataException();
        }
        return value;
    }

    private static XElement One(XElement parent, XName name) =>
        parent.Elements(name).Take(2).ToArray() is [var element] ? element : throw new InvalidDataException();

    private static string Read(XElement parent, XName name, int maximum, bool required = true) =>
        parent.Elements(name).Take(2).ToArray() switch
        {
            [] when !required => "",
            [var value] => CheckedText(value, maximum, required),
            _ => throw new InvalidDataException()
        };

    private static string CheckedText(XElement element, int maximum, bool required = true)
    {
        var value = element.Value.Trim();
        return !element.HasElements && value.Length <= maximum && (!required || value.Length != 0)
            ? value : throw new InvalidDataException();
    }

    private sealed record MatchKey(string Sender, string Recipient, string Identity, string Number, string Date)
    {
        public string Id => System.Text.Json.JsonSerializer.Serialize(new[] { Sender, Recipient, Identity, Number, Date });
    }
}

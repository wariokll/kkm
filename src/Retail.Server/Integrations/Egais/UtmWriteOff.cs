using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Grpc.Core;
using Retail.Egais.V1;
using static Retail.Server.Integrations.IntegrationStore;

namespace Retail.Server.Integrations.Egais;

internal sealed record UtmWriteOffPosition(string Form2, decimal Quantity, string[] Marks);

internal static class UtmWriteOff
{
    public const string DocumentType = "ActWriteOff_v3";
    private static readonly XNamespace Envelope = "http://fsrar.ru/WEGAIS/WB_DOC_SINGLE_01";
    private static readonly XNamespace Act = "http://fsrar.ru/WEGAIS/ActWriteOff_v3";
    private static readonly XNamespace Product = "http://fsrar.ru/WEGAIS/ProductRef_v2";
    private static readonly XNamespace Common = "http://fsrar.ru/WEGAIS/CommonV3";

    public static SubmitEgaisWriteOffRequest Normalize(SubmitEgaisWriteOffRequest request, UtmConnection source, Guid id, Guid warehouse)
    {
        Reason(request.Reason);
        if (request.Lines.Count is < 1 or > 100 || request.Lines.Sum(line => line.Marks.Count) > 200 || request.Note.Length > 500)
        {
            throw Failure(StatusCode.InvalidArgument, "Specify up to 100 lots, 200 marks and a note of up to 500 characters.");
        }
        var saved = new SubmitEgaisWriteOffRequest
        {
            Id = id.ToString(), Connection = source.Name, BusinessDate = request.BusinessDate,
            WarehouseId = warehouse.ToString(), Reason = request.Reason, Note = request.Note.Trim()
        };
        var lots = new HashSet<long>();
        var marks = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            XmlConvert.VerifyXmlChars(saved.Note);
            foreach (var line in request.Lines.OrderBy(line => line.LotId))
            {
                if (line.LotId <= 0 || !lots.Add(line.LotId) || line.QuantityMilli <= 0)
                {
                    throw Failure(StatusCode.InvalidArgument, "Every selected lot needs a positive quantity and may appear once.");
                }
                var canonical = new EgaisWriteOffLine { LotId = line.LotId, QuantityMilli = line.QuantityMilli };
                foreach (var code in line.Marks.Select(mark => mark.Trim()).Order(StringComparer.Ordinal))
                {
                    if (code.Length is 0 or > 256 || code.Any(char.IsControl) || !marks.Add(code))
                    {
                        throw Failure(StatusCode.InvalidArgument, "Provide valid, unique scanned marks.");
                    }
                    canonical.Marks.Add(XmlConvert.VerifyXmlChars(code));
                }
                saved.Lines.Add(canonical);
            }
        }
        catch (XmlException)
        {
            throw Failure(StatusCode.InvalidArgument, "The act contains characters unsupported by XML.");
        }
        return saved;
    }

    public static byte[] BuildXml(SubmitEgaisWriteOffRequest request, string participant, IEnumerable<UtmWriteOffPosition> positions)
    {
        var rows = positions.GroupBy(position => position.Form2, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select((group, index) =>
            {
                var marks = group.SelectMany(position => position.Marks).Order(StringComparer.Ordinal).ToArray();
                return new XElement(Act + "Position", new XElement(Act + "Identity", index + 1),
                    new XElement(Act + "Quantity", group.Sum(position => position.Quantity).ToString("0.############################", CultureInfo.InvariantCulture)),
                    new XElement(Act + "InformF1F2", new XElement(Act + "InformF2", new XElement(Product + "F2RegId", group.Key))),
                    marks.Length == 0 ? null : new XElement(Act + "MarkCodeInfo", marks.Select(mark => new XElement(Common + "amc", mark))));
            });
        var document = new XElement(Envelope + "Documents",
            new XAttribute(XNamespace.Xmlns + "ns", Envelope), new XAttribute(XNamespace.Xmlns + "awr", Act),
            new XAttribute(XNamespace.Xmlns + "pref", Product), new XAttribute(XNamespace.Xmlns + "ce", Common), new XAttribute("Version", "1.0"),
            new XElement(Envelope + "Owner", new XElement(Envelope + "FSRAR_ID", participant)),
            new XElement(Envelope + "Document", new XElement(Envelope + DocumentType,
                new XElement(Act + "Identity", request.Id), new XElement(Act + "Header",
                    new XElement(Act + "ActNumber", Guid.Parse(request.Id).ToString("N")),
                    new XElement(Act + "ActDate", request.BusinessDate), new XElement(Act + "TypeWriteOff", Reason(request.Reason)),
                    request.Note.Length == 0 ? null : new XElement(Act + "Note", request.Note)),
                new XElement(Act + "Content", rows))));
        return Encoding.UTF8.GetBytes(document.ToString(SaveOptions.DisableFormatting));
    }

    private static string Reason(EgaisWriteOffReason reason) => reason switch
    {
        EgaisWriteOffReason.Shortage => "Недостача",
        EgaisWriteOffReason.Damage => "Порча",
        EgaisWriteOffReason.Loss => "Потери",
        EgaisWriteOffReason.Inspection => "Проверки",
        EgaisWriteOffReason.Seizure => "Арест",
        EgaisWriteOffReason.ProductionLoss => "Производственные потери",
        EgaisWriteOffReason.Other => "Иные цели",
        _ => throw Failure(StatusCode.InvalidArgument, "Select a supported warehouse write-off reason.")
    };
}

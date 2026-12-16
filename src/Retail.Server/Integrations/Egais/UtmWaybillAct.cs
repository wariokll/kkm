using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Grpc.Core;
using Retail.Egais.V1;
using static Retail.Server.Integrations.IntegrationStore;

namespace Retail.Server.Integrations.Egais;

internal sealed record UtmActTicket(Guid? OperationId, Guid? TransportId, Guid? ReplyId, string RegistrationId, bool Accepted, bool Final,
    bool Reversal);
internal sealed record UtmSupplierReply(string SupplierId, string RegistrationId, bool Accepted);

internal static class UtmWaybillAct
{
    private static readonly XNamespace Envelope = "http://fsrar.ru/WEGAIS/WB_DOC_SINGLE_01";
    private static readonly XNamespace Act = "http://fsrar.ru/WEGAIS/ActTTNSingle_v4";
    private static readonly XNamespace Common = "http://fsrar.ru/WEGAIS/CommonV4";
    private static readonly XNamespace Ticket = "http://fsrar.ru/WEGAIS/Ticket";
    private static readonly XNamespace Confirmation = "http://fsrar.ru/WEGAIS/ConfirmTicket";

    public static SubmitEgaisActRequest Normalize(SubmitEgaisActRequest request, Guid id, Guid waybillId)
    {
        if (request.Decision is not (EgaisActDecision.Accept or EgaisActDecision.Refuse or EgaisActDecision.Differences)
            || request.Note.Length > 500 || request.Differences.Count > 1000
            || (request.Decision == EgaisActDecision.Differences) != (request.Differences.Count != 0))
        {
            throw Failure(StatusCode.InvalidArgument, "Specify an act decision and line details only for discrepancies.");
        }

        var saved = new SubmitEgaisActRequest
        {
            Id = id.ToString(), WaybillId = waybillId.ToString(), Connection = request.Connection, BusinessDate = request.BusinessDate,
            Decision = request.Decision, Note = request.Note.Trim()
        };
        if (request.HasChangeOwnership)
        {
            saved.ChangeOwnership = request.ChangeOwnership;
        }
        try
        {
            XmlConvert.VerifyXmlChars(saved.Note);
            var identities = new HashSet<string>(StringComparer.Ordinal);
            foreach (var difference in request.Differences.OrderBy(line => line.Identity, StringComparer.Ordinal))
            {
                if (difference.Identity.Length is 0 or > 80 || !identities.Add(difference.Identity)
                    || difference.ActualQuantity.Length is 0 or > 28
                    || !decimal.TryParse(difference.ActualQuantity, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var quantity)
                    || difference.RefusedMarks.Any(mark => mark.Length is 0 or > 256)
                    || difference.RefusedMarks.Distinct(StringComparer.Ordinal).Count() != difference.RefusedMarks.Count)
                {
                    throw Failure(StatusCode.InvalidArgument, "Invalid quantity, identity or mark in a discrepancy line.");
                }
                var canonical = new EgaisDifference { Identity = difference.Identity, ActualQuantity = Format(quantity) };
                canonical.RefusedMarks.AddRange(difference.RefusedMarks.Order(StringComparer.Ordinal).Select(XmlConvert.VerifyXmlChars));
                saved.Differences.Add(canonical);
            }
        }
        catch (XmlException)
        {
            throw Failure(StatusCode.InvalidArgument, "The act contains characters unsupported by XML.");
        }
        return saved;
    }

    public static byte[] BuildXml(SubmitEgaisActRequest request, EgaisWaybill bill, byte[] originalXml)
    {
        var registered = bill.Lines.ToDictionary(line => line.Identity, StringComparer.Ordinal);
        var positions = new List<XElement>(request.Differences.Count);
        var marks = request.Decision == EgaisActDecision.Differences
            ? UtmDocuments.ReadWaybillMarks(originalXml) : null;
        foreach (var line in request.Differences)
        {
            if (!registered.TryGetValue(line.Identity, out var ordered)
                || !decimal.TryParse(ordered.Quantity, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var declared))
            {
                throw Failure(StatusCode.InvalidArgument, "The discrepancy does not match an incoming waybill line.");
            }
            var actual = decimal.Parse(line.ActualQuantity, CultureInfo.InvariantCulture);
            if (actual >= declared || (ordered.UnitType == "Packed" && actual != decimal.Truncate(actual)))
            {
                throw Failure(StatusCode.InvalidArgument, "Enter the actual lower quantity in the unit of the waybill line.");
            }
            var expectedMarks = marks!.GetValueOrDefault(line.Identity) ?? [];
            if (line.RefusedMarks.Any(mark => !expectedMarks.Contains(mark))
                || expectedMarks.Count != 0 && line.RefusedMarks.Count != declared - actual)
            {
                throw Failure(StatusCode.InvalidArgument, "The refused marks must match the missing quantity and the original waybill line.");
            }
            positions.Add(new XElement(Act + "Position", new XElement(Act + "Identity", line.Identity),
                new XElement(Act + "InformF2RegId", ordered.RegisteredForm2), new XElement(Act + "RealQuantity", line.ActualQuantity),
                line.RefusedMarks.Count == 0 ? null
                    : new XElement(Act + "MarkInfo", line.RefusedMarks.Select(mark => new XElement(Common + "amc", mark)))));
        }

        var choice = request.Decision switch
        {
            EgaisActDecision.Accept => "Accepted",
            EgaisActDecision.Refuse => "Rejected",
            _ => "Differences"
        };
        var document = new XDocument(new XElement(Envelope + "Documents",
            new XAttribute(XNamespace.Xmlns + "ns", Envelope), new XAttribute(XNamespace.Xmlns + "wa", Act),
            new XAttribute(XNamespace.Xmlns + "ce", Common), new XAttribute("Version", "1.0"),
            new XElement(Envelope + "Owner", new XElement(Envelope + "FSRAR_ID", bill.Summary.RecipientId)),
            new XElement(Envelope + "Document", new XElement(Envelope + "WayBillAct_v4",
                new XElement(Act + "Identity", request.Id), new XElement(Act + "Header",
                    new XElement(Act + "IsAccept", choice), new XElement(Act + "ACTNUMBER", Guid.Parse(request.Id).ToString("N")),
                    new XElement(Act + "ActDate", request.BusinessDate), new XElement(Act + "WBRegId", bill.Summary.RegistrationId),
                    request.Note.Length == 0 ? null : new XElement(Act + "Note", request.Note)),
                new XElement(Act + "Content", positions),
                request.HasChangeOwnership ? new XElement(Act + "Transport",
                    new XElement(Act + "ChangeOwnership", request.ChangeOwnership ? "IsChange" : "NotChange")) : null))));
        return Encoding.UTF8.GetBytes(document.ToString(SaveOptions.DisableFormatting));
    }

    public static Guid? ReadSubmission(byte[] payload)
    {
        var root = UtmDocuments.ReadXml(payload, 256 * 1024);
        var url = root.Name == "A" ? root.Element("url")?.Value.Trim() : null;
        if (Guid.TryParse(url, out var id) && id != Guid.Empty)
        {
            return id;
        }
        return null;
    }

    public static UtmActTicket? ReadTicket(byte[] bytes, string participant, Guid? replyId, string documentType = "WayBillAct_v4")
    {
        var root = UtmDocuments.ReadXml(bytes, 4_194_304);
        if (root.Name != Envelope + "Documents" || root.Element(Envelope + "Owner")?.Element(Envelope + "FSRAR_ID")?.Value.Trim() != participant
            || root.Element(Envelope + "Document")?.Element(Envelope + "Ticket") is not { } ticket
            || !string.Equals(ticket.Element(Ticket + "DocType")?.Value.Trim(), documentType, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var operation = ParseGuid(ticket.Element(Ticket + "Identity")?.Value);
        var transport = ParseGuid(ticket.Element(Ticket + "TransportId")?.Value);
        var code = ticket.Element(Ticket + "OperationResult");
        var reason = code?.Element(Ticket + "OperationName")?.Value.Trim();
        var final = reason is "Confirm" or "UnConfirm";
        var outcome = final ? code?.Element(Ticket + "OperationResult")?.Value.Trim()
            : ticket.Element(Ticket + "Result")?.Element(Ticket + "Conclusion")?.Value.Trim();
        return outcome is "Accepted" or "Rejected"
            ? new UtmActTicket(operation, transport, replyId, ticket.Element(Ticket + "RegID")?.Value.Trim() ?? "", outcome == "Accepted", final,
                reason == "UnConfirm")
            : null;
    }

    internal static Guid? ParseGuid(string? value) => Guid.TryParse(value, out var id) && id != Guid.Empty ? id : null;

    public static UtmSupplierReply? ReadSupplierReply(byte[] payload)
    {
        var root = UtmDocuments.ReadXml(payload, 4_194_304);
        var supplier = root.Element(Envelope + "Owner")?.Element(Envelope + "FSRAR_ID")?.Value.Trim();
        var header = root.Element(Envelope + "Document")?.Element(Envelope + "ConfirmTicket")?.Element(Confirmation + "Header");
        var registration = header?.Element(Confirmation + "WBRegId")?.Value.Trim();
        var decision = header?.Element(Confirmation + "IsConfirm")?.Value.Trim();
        var date = header?.Element(Confirmation + "TicketDate")?.Value.Trim();
        return root.Name == Envelope + "Documents" && supplier is not null && UtmConnections.IsParticipantId(supplier)
            && registration is { Length: > 0 and <= 80 } && decision is ("Accepted" or "Rejected")
            && DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            ? new UtmSupplierReply(supplier, registration, decision == "Accepted") : null;
    }

    private static string Format(decimal amount) => amount.ToString("0.############################", CultureInfo.InvariantCulture);
}

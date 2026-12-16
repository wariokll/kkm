using System.Globalization;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

internal sealed partial class UtmEmulator
{
    private const string Recipient = "030000100001";
    private const string Sender = "030000100002";
    private const string Envelope = "http://fsrar.ru/WEGAIS/WB_DOC_SINGLE_01";
    private const string Waybill = "http://fsrar.ru/WEGAIS/TTNSingle_v4";
    private const string Registration = "http://fsrar.ru/WEGAIS/TTNInformF2";
    private const string Client = "http://fsrar.ru/WEGAIS/ClientRef_v2";
    private const string Product = "http://fsrar.ru/WEGAIS/ProductRef_v2";
    private const string Common = "http://fsrar.ru/WEGAIS/CommonV4";
    private int _failRegistration;
    private int _changeFirstWaybill;
    private int _ambiguousRegistration;
    private int _extraWaybillLinks;

    public void FailRegistrationOnce() => Interlocked.Exchange(ref _failRegistration, 1);
    public void ChangeFirstWaybill() => Interlocked.Exchange(ref _changeFirstWaybill, 1);
    public void AddAmbiguousRegistration() => Interlocked.Exchange(ref _ambiguousRegistration, 1);
    public void AddExtraWaybillLinks(int count) => Interlocked.Exchange(ref _extraWaybillLinks, count);

    public WebApplication CreateHost(int port)
    {
        var host = WebApplication.CreateSlimBuilder();
        host.Logging.ClearProviders();
        host.WebHost.ConfigureKestrel(server => server.Listen(System.Net.IPAddress.Loopback, port));
        var app = host.Build();
        app.MapGet("/opt/out", (int offset, int limit) =>
        {
            var documents = new List<(string Path, string? FileId)>
            {
                ("FORMF2REGINFO/2", "fixture-registration-b"),
                ("WayBill_v4/1", "fixture-waybill-a"),
                ("WayBill_v4/3", "fixture-invalid"),
                ("Ticket/90", "fixture-ticket"),
                ("WayBill_v4/2", null),
                ("FORMF2REGINFO/1", "fixture-registration-a"),
                ("WayBill_v4/9", "fixture-missing")
            };
            if (Volatile.Read(ref _ambiguousRegistration) == 1)
            {
                documents.Add(("FORMF2REGINFO/4", "fixture-registration-b-conflicting"));
            }
            if (Volatile.Read(ref _actsEnabled) == 1)
            {
                for (var index = 10; index <= 14; index++)
                {
                    documents.Add(($"WayBill_v4/{index}", $"fixture-waybill-{index}"));
                    documents.Add(($"FORMF2REGINFO/{index}", $"fixture-registration-{index}"));
                }
            }
            for (var index = 0; index < Volatile.Read(ref _extraWaybillLinks); index++)
            {
                documents.Add(("WayBill_v4/1", $"fixture-extra-waybill-{index}"));
            }
            var links = documents.Select(document =>
                new XElement("url", document.FileId is { } id ? new XAttribute("fileId", id) : null,
                    $"http://localhost:8080/opt/out/{document.Path}"));
            var ticketLinks = _tickets.OrderBy(ticket => ticket.Key)
                .Select(ticket => new XElement("url", new XAttribute("replyId", ticket.Value.Act.Transport),
                    $"http://localhost:8080/opt/out/Ticket/{ticket.Key}"));
            var supplierLinks = _supplierReplies.Keys.Order()
                .Select(id => new XElement("url", $"http://localhost:8080/opt/out/WayBillTicket/{id}"));
            var page = new XElement("A", links.Concat(ticketLinks).Concat(supplierLinks).Concat(RegisterLinks()).Skip(offset).Take(limit),
                new XElement("ver", "1"));
            return Xml(page.ToString(SaveOptions.DisableFormatting));
        });
        app.MapGet("/opt/out/WayBill_v4/{id:int}", (int id) => id switch
        {
            1 => Xml(BuildWaybill("A", Volatile.Read(ref _changeFirstWaybill) == 0 ? 6 : 8)),
            2 => Xml(BuildWaybill("B", 2)),
            3 => Xml("<NotAWaybill />"),
            10 when Volatile.Read(ref _actsEnabled) == 1 => Xml(BuildWaybill("C", 12)),
            >= 11 and <= 14 when Volatile.Read(ref _actsEnabled) == 1 =>
                Xml(BuildWaybill(((char)('C' + id - 10)).ToString(), 2)),
            _ => Results.NotFound()
        });
        app.MapGet("/opt/out/FORMF2REGINFO/{id:int}", (int id) =>
        {
            if (id == 1 && Interlocked.Exchange(ref _failRegistration, 0) == 1)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
            return id switch
            {
                1 => Xml(BuildRegistration("A")),
                2 => Xml(BuildRegistration("B")),
                4 => Xml(BuildRegistration("B", registrationId: "TTN-TEST-B-OTHER")),
                >= 10 and <= 14 when Volatile.Read(ref _actsEnabled) == 1 =>
                    Xml(BuildRegistration(((char)('C' + id - 10)).ToString())),
                _ => Results.NotFound()
            };
        });
        MapActRoutes(app);
        MapRegisterRoutes(app);
        MapChequeRoutes(app);
        return app;
    }

    private static IResult Xml(string value) => Results.Text(value, "application/xml");

    private static string BuildWaybill(string suffix, int quantity) => $"""
        <eg:Documents xmlns:eg="{Envelope}" xmlns:w="{Waybill}" xmlns:c="{Client}" xmlns:p="{Product}" xmlns:cf="{Common}">
          <eg:Owner><eg:FSRAR_ID>{Sender}</eg:FSRAR_ID></eg:Owner>
          <eg:Document><eg:WayBill_v4>
            <w:Identity>Sender-{suffix}</w:Identity>
            <w:Header>
              <w:NUMBER>BILL-{suffix}</w:NUMBER><w:Date>2030-01-01</w:Date>
              {Parties("w")}
            </w:Header>
            <w:Content>
              <w:Position>
                <w:Identity>1</w:Identity>
                <w:Product><p:FullName>Тестовая бутылка</p:FullName><p:AlcCode>0000000000000000001</p:AlcCode><p:UnitType>Packed</p:UnitType></w:Product>
                <w:Quantity>{quantity.ToString(CultureInfo.InvariantCulture)}</w:Quantity><w:Price>100.00</w:Price>
                <w:InformF2><cf:F2RegId>FB-SUPPLIER</cf:F2RegId>{(suffix == "E" ? """
                <cf:MarkInfo><cf:boxpos><cf:amclist><cf:amc>FIXTURE-MARK-1</cf:amc><cf:amc>FIXTURE-MARK-2</cf:amc></cf:amclist></cf:boxpos></cf:MarkInfo>
                """ : suffix == "C" ? $"""
                <cf:MarkInfo><cf:boxpos><cf:amclist><cf:amc>{ChequeMark}</cf:amc><cf:amc>{SecondChequeMark}</cf:amc>
                <cf:amc>{CashChequeMark}</cf:amc><cf:amc>{UncertainCashChequeMark}</cf:amc>
                <cf:amc>{CancelChequeMark}</cf:amc><cf:amc>{UncertainCancellationMark}</cf:amc>
                <cf:amc>{CardChequeMark}</cf:amc><cf:amc>{CardCancelledChequeMark}</cf:amc>
                <cf:amc>{BonusChequeMark}</cf:amc><cf:amc>{UncertainBonusChequeMark}</cf:amc>
                <cf:amc>{CardRefundChequeMark}</cf:amc><cf:amc>{UncertainCardRefundChequeMark}</cf:amc></cf:amclist></cf:boxpos></cf:MarkInfo>
                """ : "")}</w:InformF2>
              </w:Position>
              <w:Position>
                <w:Identity>2</w:Identity>
                <w:Product><p:FullName>Тестовый разлив</p:FullName><p:AlcCode>0000000000000000002</p:AlcCode><p:UnitType>Unpacked</p:UnitType></w:Product>
                <w:Quantity>0.1250</w:Quantity><w:Price>130.00</w:Price>
              </w:Position>
            </w:Content>
          </eg:WayBill_v4></eg:Document>
        </eg:Documents>
        """;

    private static string BuildRegistration(string suffix, string? registrationId = null) => $"""
        <eg:Documents xmlns:eg="{Envelope}" xmlns:r="{Registration}" xmlns:c="{Client}">
          <eg:Document><eg:TTNInformF2Reg>
            <r:Header>
              <r:Identity>Sender-{suffix}</r:Identity><r:WBRegId>{registrationId ?? "TTN-TEST-" + suffix}</r:WBRegId>
              <r:WBNUMBER>BILL-{suffix}</r:WBNUMBER><r:WBDate>2030-01-01</r:WBDate>
              {Parties("r")}
            </r:Header>
            <r:Content>
              <r:Position><r:Identity>2</r:Identity><r:InformF2RegId>FB-{suffix}2</r:InformF2RegId></r:Position>
              <r:Position><r:Identity>1</r:Identity><r:InformF2RegId>FB-{suffix}1</r:InformF2RegId></r:Position>
            </r:Content>
          </eg:TTNInformF2Reg></eg:Document>
        </eg:Documents>
        """;

    private static string Parties(string prefix) => $"""
        <{prefix}:Shipper><c:UL><c:ClientRegId>{Sender}</c:ClientRegId><c:FullName>Тестовый поставщик</c:FullName></c:UL></{prefix}:Shipper>
        <{prefix}:Consignee><c:FL><c:ClientRegId>{Recipient}</c:ClientRegId><c:FullName>Тестовый получатель</c:FullName></c:FL></{prefix}:Consignee>
        """;
}

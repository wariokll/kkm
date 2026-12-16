using System.Collections.Concurrent;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

internal sealed partial class UtmEmulator
{
    private static readonly XNamespace ActNamespace = "http://fsrar.ru/WEGAIS/ActTTNSingle_v4";
    private static readonly XNamespace WriteOffNamespace = "http://fsrar.ru/WEGAIS/ActWriteOff_v3";
    private const string TicketNamespace = "http://fsrar.ru/WEGAIS/Ticket";
    private const string ConfirmationNamespace = "http://fsrar.ru/WEGAIS/ConfirmTicket";
    private readonly ConcurrentDictionary<Guid, SubmittedAct> _acts = new();
    private readonly ConcurrentDictionary<Guid, SubmittedAct> _writeOffs = new();
    private readonly ConcurrentDictionary<int, FixtureTicket> _tickets = new();
    private readonly ConcurrentDictionary<int, string> _supplierReplies = new();
    private int _actsEnabled;
    private int _ticketNumber = 100;
    private int _posts;
    private int _writeOffPosts;

    public int Posts => Volatile.Read(ref _posts);
    public int WriteOffPosts => Volatile.Read(ref _writeOffPosts);

    public void EnableActs() => Interlocked.Exchange(ref _actsEnabled, 1);

    public XElement ActBody(Guid id) => _acts[id].Body;
    public XElement WriteOffBody(Guid id) => _writeOffs[id].Body;

    public void IssueWriteOffTicket(Guid id, bool final, bool accepted, bool wrongOwner = false) =>
        AddTicket(new FixtureTicket(_writeOffs[id], final, accepted, WrongRegistration: false, wrongOwner));

    public void IssueFinalTicket(Guid id, bool accepted, bool wrongRegistration = false) =>
        AddTicket(new FixtureTicket(_acts[id], Final: true, accepted, wrongRegistration));

    public void IssueSupplierReply(Guid id, bool accepted, bool wrongSender = false)
    {
        var number = Interlocked.Increment(ref _ticketNumber);
        var registration = _acts[id].Registration;
        var sender = wrongSender ? "030000100003" : Sender;
        var outcome = accepted ? "Accepted" : "Rejected";
        _supplierReplies[number] = $"""
            <eg:Documents xmlns:eg="{Envelope}" xmlns:t="{ConfirmationNamespace}">
              <eg:Owner><eg:FSRAR_ID>{sender}</eg:FSRAR_ID></eg:Owner>
              <eg:Document><eg:ConfirmTicket><t:Header>
                <t:IsConfirm>{outcome}</t:IsConfirm><t:TicketNumber>{number}</t:TicketNumber>
                <t:TicketDate>2030-01-01</t:TicketDate><t:WBRegId>{registration}</t:WBRegId>
              </t:Header></eg:ConfirmTicket></eg:Document>
            </eg:Documents>
            """;
    }

    private void MapActRoutes(WebApplication app)
    {
        app.MapPost("/opt/in/WayBillAct_v4", async (HttpContext context) =>
        {
            Interlocked.Increment(ref _posts);
            var data = await context.Request.ReadFormAsync(context.RequestAborted);
            var file = data.Files.GetFile("xml_file");
            if (file is null)
            {
                return Results.BadRequest();
            }
            await using var stream = file.OpenReadStream();
            var source = await XElement.LoadAsync(stream, LoadOptions.None, context.RequestAborted);
            XNamespace envelope = Envelope;
            var act = source.Element(envelope + "Document")?.Element(envelope + "WayBillAct_v4");
            var header = act?.Element(ActNamespace + "Header");
            if (source.Element(envelope + "Owner")?.Element(envelope + "FSRAR_ID")?.Value != Recipient
                || !Guid.TryParse(act?.Element(ActNamespace + "Identity")?.Value, out var id)
                || header?.Element(ActNamespace + "WBRegId")?.Value is not { } registration
                || header.Element(ActNamespace + "IsAccept")?.Value is not { } decision || act is null)
            {
                return Results.BadRequest();
            }
            var saved = new SubmittedAct(id, Guid.NewGuid(), registration, decision, act);
            if (!_acts.TryAdd(id, saved))
            {
                return Results.StatusCode(StatusCodes.Status409Conflict);
            }
            AddTicket(new FixtureTicket(saved, Final: false, Accepted: true, WrongRegistration: false));
            if (registration == "TTN-TEST-E")
            {
                context.Abort();
                return Results.Empty;
            }
            return Xml($"<A><url>{saved.Transport:D}</url><ver>2</ver></A>");
        });
        app.MapPost("/opt/in/ActWriteOff_v3", async (HttpContext context) =>
        {
            Interlocked.Increment(ref _writeOffPosts);
            var data = await context.Request.ReadFormAsync(context.RequestAborted);
            if (data.Files.GetFile("xml_file") is not { } file)
            {
                return Results.BadRequest();
            }
            await using var stream = file.OpenReadStream();
            var source = await XElement.LoadAsync(stream, LoadOptions.None, context.RequestAborted);
            XNamespace envelope = Envelope;
            var act = source.Element(envelope + "Document")?.Element(envelope + "ActWriteOff_v3");
            if (source.Element(envelope + "Owner")?.Element(envelope + "FSRAR_ID")?.Value != Recipient
                || act is null || !Guid.TryParse((string?)act.Element(WriteOffNamespace + "Identity"), out var id))
            {
                return Results.BadRequest();
            }
            var saved = new SubmittedAct(id, Guid.NewGuid(), "AWO-FIXTURE-" + id.ToString("N")[..12], "", act, "ActWriteOff_v3");
            if (!_writeOffs.TryAdd(id, saved))
            {
                return Results.Conflict();
            }
            if ((string?)act.Element(WriteOffNamespace + "Header")?.Element(WriteOffNamespace + "Note") == "Fixture lost reply")
            {
                context.Abort();
                return Results.Empty;
            }
            return Xml($"<A><url>{saved.Transport:D}</url><ver>2</ver></A>");
        });
        app.MapGet("/opt/out/Ticket/{id:int}", (int id) =>
        {
            if (id == 90)
            {
                return Xml("<OtherDocument />");
            }
            return _tickets.TryGetValue(id, out var ticket) ? Xml(BuildTicket(ticket)) : Results.NotFound();
        });
        app.MapGet("/opt/out/WayBillTicket/{id:int}", (int id) =>
            _supplierReplies.TryGetValue(id, out var reply) ? Xml(reply) : Results.NotFound());
    }

    private void AddTicket(FixtureTicket ticket) =>
        _tickets[Interlocked.Increment(ref _ticketNumber)] = ticket;

    private static string BuildTicket(FixtureTicket ticket)
    {
        var outcome = ticket.Accepted ? "Accepted" : "Rejected";
        var operation = ticket.Act.Decision == "Rejected" ? "UnConfirm" : "Confirm";
        var result = ticket.Final
            ? $"<t:OperationResult><t:OperationName>{operation}</t:OperationName><t:OperationResult>{outcome}</t:OperationResult></t:OperationResult>"
            : $"<t:Result><t:Conclusion>{outcome}</t:Conclusion></t:Result>";
        return $"""
            <eg:Documents xmlns:eg="{Envelope}" xmlns:t="{TicketNamespace}">
              <eg:Owner><eg:FSRAR_ID>{(ticket.WrongOwner ? Sender : Recipient)}</eg:FSRAR_ID></eg:Owner>
              <eg:Document><eg:Ticket>
                <t:Identity>{ticket.Act.Identity:D}</t:Identity><t:TransportId>{ticket.Act.Transport:D}</t:TransportId>
                <t:RegID>{(ticket.WrongRegistration ? "TTN-OTHER" : ticket.Act.Registration)}</t:RegID>
                <t:DocType>{ticket.Act.DocumentType}</t:DocType>
                {result}
              </eg:Ticket></eg:Document>
            </eg:Documents>
            """;
    }

    private sealed record SubmittedAct(Guid Identity, Guid Transport, string Registration, string Decision, XElement Body,
        string DocumentType = "WayBillAct_v4");
    private sealed record FixtureTicket(SubmittedAct Act, bool Final, bool Accepted, bool WrongRegistration, bool WrongOwner = false);
}

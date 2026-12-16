using System.Collections.Concurrent;
using System.Globalization;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

internal sealed partial class UtmEmulator
{
    private const string RegisterNamespace = "http://fsrar.ru/WEGAIS/ReplyRests_v2";
    private readonly ConcurrentDictionary<int, RegisterDocument> _registerDocuments = new();
    private readonly string _registerParticipant;
    private int _registerPosts;

    public int RegisterPosts => Volatile.Read(ref _registerPosts);

    public UtmEmulator(string registerParticipant = Recipient) => _registerParticipant = registerParticipant;

    public void AddRegisterReply(Guid? transport, DateTimeOffset reportedAt, bool wrongOwner = false, string bottleQuantity = "2.0000")
    {
        var moscow = TimeZoneInfo.ConvertTime(reportedAt, TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow"));
        var dateText = moscow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture);
        var owner = wrongOwner ? Sender : _registerParticipant;
        var xml = $"""
            <eg:Documents xmlns:eg="{Envelope}" xmlns:r="{RegisterNamespace}" xmlns:p="{Product}">
              <eg:Owner><eg:FSRAR_ID>{owner}</eg:FSRAR_ID></eg:Owner>
              <eg:Document><eg:ReplyRests_v2>
                <r:RestsDate>{dateText}</r:RestsDate>
                <r:Products>
                  {Position("FB-E1", "0000000000000000001", "1.0000")}
                  {Position("FB-C2", "0000000000000000002", "0.1000")}
                  {Position("FB-X1", "0000000000000000003", "7.0000")}
                  {Position("FB-C1", "0000000000000000001", bottleQuantity)}
                </r:Products>
              </eg:ReplyRests_v2></eg:Document>
            </eg:Documents>
            """;
        _registerDocuments[Interlocked.Increment(ref _ticketNumber)] = new RegisterDocument(transport, xml);

        static string Position(string form2, string code, string quantity) => $"""
            <r:StockPosition><r:Quantity>{quantity}</r:Quantity><r:InformF2RegId>{form2}</r:InformF2RegId>
              <r:Product><p:AlcCode>{code}</p:AlcCode></r:Product></r:StockPosition>
            """;
    }

    private IEnumerable<XElement> RegisterLinks() => _registerDocuments.OrderBy(document => document.Key)
        .Select(document => new XElement("url",
            document.Value.Transport is { } transport ? new XAttribute("replyId", transport) : null,
            $"http://localhost:8080/opt/out/ReplyRests_v2/{document.Key}"));

    private void MapRegisterRoutes(WebApplication app)
    {
        app.MapPost("/opt/in/QueryRests_v2", async (HttpContext context) =>
        {
            Interlocked.Increment(ref _registerPosts);
            var data = await context.Request.ReadFormAsync(context.RequestAborted);
            var file = data.Files.GetFile("xml_file");
            if (file is null)
            {
                return Results.BadRequest();
            }
            await using var stream = file.OpenReadStream();
            var root = await XElement.LoadAsync(stream, LoadOptions.None, context.RequestAborted);
            XNamespace ns = Envelope;
            if (root.Name != ns + "Documents" || root.Element(ns + "Owner")?.Element(ns + "FSRAR_ID")?.Value != _registerParticipant
                || root.Element(ns + "Document")?.Element(ns + "QueryRests_v2") is null)
            {
                return Results.BadRequest();
            }
            return Xml($"<A><url>{Guid.NewGuid():D}</url><ver>2</ver></A>");
        });
        app.MapGet("/opt/out/ReplyRests_v2/{id:int}", (int id) =>
            _registerDocuments.TryGetValue(id, out var document) ? Xml(document.Xml) : Results.NotFound());
    }

    private sealed record RegisterDocument(Guid? Transport, string Xml);
}

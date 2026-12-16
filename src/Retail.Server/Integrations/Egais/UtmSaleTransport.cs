using System.Net;
using System.Net.Http.Headers;
using System.Xml;
using System.Xml.Linq;
using Grpc.Core;
using Retail.Inventory;
using Retail.Inventory.V1;
using static Retail.Server.Integrations.IntegrationStore;

namespace Retail.Server.Integrations.Egais;

internal sealed class UtmSaleTransport(UtmConnections connections, IntegrationStore exchange, IHttpClientFactory clients) : IEgaisSaleTransport
{
    public const string Operation = "submit-sale-cheque";

    public async Task<EgaisSaleDestination> ResolveAsync(string connection, CancellationToken token)
    {
        var target = ResolveCancellation(connection);
        if (await exchange.ResolveAsync(UtmInboxAdapter.AdapterName, Operation, DateOnly.FromDateTime(target.LocalTime), token) is not { Enabled: true })
        {
            throw Failure(StatusCode.FailedPrecondition, "There is no enabled EGAIS cheque rule for the current business date.");
        }
        return target;
    }

    public EgaisSaleDestination ResolveCancellation(string connection)
    {
        var source = connections.Find(connection)
            ?? throw Failure(StatusCode.FailedPrecondition, "The selected UTM connection is not configured.");
        var local = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, source.RegisterTimeZone).DateTime;
        return new EgaisSaleDestination(source.ParticipantId, local);
    }

    public async Task<EgaisSaleTransportReply> SendAsync(string connection, Guid reservation, byte[] document)
    {
        var source = connections.Find(connection)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            using var client = clients.CreateClient(UtmInboxAdapter.AdapterName);
            using var multipart = new MultipartFormDataContent();
            using var xml = new ByteArrayContent(document);
            xml.Headers.ContentType = new MediaTypeHeaderValue("application/xml");
            multipart.Add(xml, "xml_file", $"{reservation:N}.xml");
            using var submit = new HttpRequestMessage(HttpMethod.Post, new Uri(source.BaseAddress, "xml?type=ChequeV3"))
            {
                Content = multipart
            };
            using var response = await client.SendAsync(submit, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode && response.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity))
            {
                return new(EgaisSaleChequeStatus.Unknown, "utm-http-error");
            }
            var answer = UtmDocuments.ReadXml(await UtmInboxAdapter.ReadBytesAsync(response, 64 * 1024, timeout.Token), 64 * 1024);
            return ParseReply(answer, response.IsSuccessStatusCode);
        }
        catch (Exception problem) when (problem is HttpRequestException or IOException or InvalidDataException or XmlException or OperationCanceledException)
        {
            return new(EgaisSaleChequeStatus.Unknown, "utm-reply-unavailable");
        }
    }

    public EgaisSaleTransportReply ReadRetainedReply(byte[] payload)
    {
        try
        {
            return ParseReply(UtmDocuments.ReadXml(payload, 16 * 1024), success: true);
        }
        catch (XmlException)
        {
            return new(EgaisSaleChequeStatus.Unknown, "invalid-utm-reply");
        }
    }

    private static EgaisSaleTransportReply ParseReply(XElement answer, bool success)
    {
        if (IsOnlineRejection(answer))
        {
            return new(EgaisSaleChequeStatus.Rejected, "utm-online-rejected");
        }
        if (answer.Name != "A")
        {
            return new(EgaisSaleChequeStatus.Unknown, "utm-unrecognized-reply");
        }
        var errors = answer.Elements("error").ToArray();
        var urls = answer.Elements("url").ToArray();
        var signatures = answer.Elements("sign").ToArray();
        var results = answer.Elements("result").ToArray();
        if (errors.Length == 1 && results.Length == 0 && urls.Length == 0 && signatures.Length == 0
            && errors[0].Value.TrimStart().StartsWith("Невалидные марки:", StringComparison.OrdinalIgnoreCase))
        {
            return new(EgaisSaleChequeStatus.Rejected, "utm-invalid-marks");
        }
        if (errors.Length == 0 && urls.Length == 0 && signatures.Length == 0 && results.Length == 1 && IsOnlineRejection(results[0]))
        {
            return new(EgaisSaleChequeStatus.Rejected, "utm-online-rejected");
        }
        if (success && errors.Length == 0 && results.Length == 0 && urls.Length == 1 && signatures.Length == 1
            && urls[0].Value.Trim() is { Length: > 0 and <= 2000 } url && Uri.TryCreate(url, UriKind.Absolute, out var address)
            && address.Scheme is "http" or "https" && address.UserInfo.Length == 0
            && signatures[0].Value.Trim() is { Length: 128 or 256 } sign && sign.All(Uri.IsHexDigit))
        {
            return new(EgaisSaleChequeStatus.Signed, "utm-signed", url, sign);
        }
        return new(EgaisSaleChequeStatus.Unknown, "utm-unrecognized-reply");
    }

    private static bool IsOnlineRejection(XElement result) =>
        result.Name == "result" && result.Element("number")?.Value.Trim() == "1"
        && result.Element("text")?.Value.TrimStart().StartsWith("Проверка не пройдена:", StringComparison.OrdinalIgnoreCase) == true;
}

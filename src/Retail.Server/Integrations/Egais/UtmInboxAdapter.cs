using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Xml;
using System.Xml.Linq;
using Google.Protobuf;
using Retail.Egais.V1;

namespace Retail.Server.Integrations.Egais;

internal sealed class UtmInboxAdapter(UtmConnections sources, IHttpClientFactory clients, EgaisInboxStore store) : IIntegrationAdapter
{
    public const string AdapterName = "egais-utm";
    public const string ReceiveOperation = "receive-waybills";
    public const string SendActOperation = "send-waybill-act";
    public const string SendWriteOffOperation = "send-write-off";
    public const string QueryRegisterOperation = "query-register-balance";
    private const int MaxDocumentBytes = 4 * 1024 * 1024;
    private const int MaxListBytes = 256 * 1024;

    public string Name => AdapterName;
    public bool Supports(string operation) => sources.HasConnections
        && operation is (ReceiveOperation or SendActOperation or SendWriteOffOperation or QueryRegisterOperation);

    public Task<AdapterResult> ExecuteAsync(AdapterRequest request, CancellationToken token) => request.Operation switch
    {
        SendActOperation => SendActAsync(request, token),
        SendWriteOffOperation => SendWriteOffAsync(request, token),
        QueryRegisterOperation => SendRegisterQueryAsync(request, token),
        _ => ReceiveInboxAsync(request, token)
    };

    private async Task<AdapterResult> ReceiveInboxAsync(AdapterRequest request, CancellationToken token)
    {
        UtmRefreshCommand command;
        try
        {
            command = UtmRefreshCommand.Parser.ParseFrom(request.Payload.Span);
        }
        catch (InvalidProtocolBufferException)
        {
            return new AdapterResult(IntegrationOutcome.Rejected, "invalid-inbox-request");
        }

        if (command.Offset is < 0 or > 1_000_000 || command.PageSize is < 1 or > 20
            || sources.Find(command.Connection) is not { } source || source.ParticipantId != command.ParticipantId)
        {
            return new AdapterResult(IntegrationOutcome.Rejected, "invalid-inbox-request");
        }

        using var client = clients.CreateClient(AdapterName);
        try
        {
            var result = await ReceiveAsync(client, source, request.Id, null, command.Offset, command.PageSize, token);
            return new AdapterResult(IntegrationOutcome.Succeeded, "inbox-page-received", result.ToByteArray());
        }
        catch (HttpRequestException problem) when (problem.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            || (int?)problem.StatusCode >= 500)
        {
            // Re-reading pages is safe because documents are stored by their transport identity.
            return new AdapterResult(IntegrationOutcome.Retry, "utm-unavailable");
        }
        catch (HttpRequestException)
        {
            return new AdapterResult(IntegrationOutcome.NeedsReview, "utm-refused");
        }
        catch (Exception problem) when (problem is InvalidDataException or XmlException)
        {
            return new AdapterResult(IntegrationOutcome.NeedsReview, "invalid-utm-inbox");
        }
    }

    public async Task<EgaisRefreshResult> PollRegisterAsync(UtmConnection source, RegisterPoll poll, CancellationToken token)
    {
        using var client = clients.CreateClient(AdapterName);
        return await ReceiveAsync(client, source, null, poll, poll.Offset, 20, token);
    }

    private async Task<EgaisRefreshResult> ReceiveAsync(HttpClient client, UtmConnection source, Guid? id, RegisterPoll? register,
        int offset, int pageSize,
        CancellationToken token)
    {
        var path = string.Create(CultureInfo.InvariantCulture, $"opt/out?offset={offset}&limit={pageSize}");
        var payload = await ReadBytesAsync(client, new Uri(source.BaseAddress, path), MaxListBytes, token);
        var root = UtmDocuments.ReadXml(payload, MaxListBytes);
        if (root.Name != XName.Get("A"))
        {
            throw new InvalidDataException();
        }

        var links = root.Elements("url").Take(pageSize + 1).ToArray();
        if (links.Length > pageSize)
        {
            throw new InvalidDataException();
        }
        var result = new EgaisRefreshResult { NextOffset = offset + links.Length, HasMore = links.Length == pageSize };
        var seen = new HashSet<(UtmDocumentKind Kind, string Transport, string Checksum)>();
        foreach (var record in links)
        {
            if (UtmDocuments.ReadLink(record) is not { } link || register is not null && !MatchesPoll(link, register))
            {
                continue;
            }

            byte[] document;
            try
            {
                document = await ReadBytesAsync(client, new Uri(source.BaseAddress, link.Path), MaxDocumentBytes, token);
            }
            catch (HttpRequestException problem) when (problem.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                result.Unavailable++;
                continue;
            }
            catch (InvalidDataException)
            {
                result.Unavailable++;
                continue;
            }

            if (link.Kind == UtmDocumentKind.Ticket)
            {
                if (id.HasValue && await ApplyTicketAsync(source, link, document, token))
                {
                    result.ActTicketsApplied++;
                }
                else if (id.HasValue && await ApplyWriteOffTicketAsync(source, link, document, token))
                {
                    result.WriteOffTicketsApplied++;
                }
                else if (link.ReplyId is { } transport && IsRegisterRejection(source, transport, document)
                    && await store.ApplyRegisterEvidenceAsync(source, transport, document, null, "utm-register-rejected", token))
                {
                    result.RegisterRepliesApplied++;
                }
                continue;
            }
            if (link.Kind == UtmDocumentKind.SupplierReply)
            {
                if (await ApplySupplierReplyAsync(source, document, token))
                {
                    result.SupplierRepliesApplied++;
                }
                continue;
            }
            if (link.Kind == UtmDocumentKind.RegisterReply)
            {
                if ((link.ReplyId is not null || record.Attribute("replyId") is null)
                    && await ApplyRegisterReplyAsync(source, link.ReplyId, document, token))
                {
                    result.RegisterRepliesApplied++;
                }
                continue;
            }

            var received = UtmDocuments.Parse(link, document, source.ParticipantId);
            if (!seen.Add((received.Kind, received.TransportId, Convert.ToHexStringLower(received.Digest))))
            {
                continue;
            }
            switch (await store.SaveAsync(source, id!.Value, received, token))
            {
                case UtmImportResult.Added:
                    result.Added++;
                    break;
                case UtmImportResult.Unchanged:
                    result.Unchanged++;
                    break;
                case UtmImportResult.Invalid:
                    result.Invalid++;
                    break;
                case UtmImportResult.Conflict:
                    result.Conflicts++;
                    break;
            }
        }
        return result;
    }

    private static bool MatchesPoll(UtmLink link, RegisterPoll poll) => link.Kind switch
    {
        UtmDocumentKind.RegisterReply => link.ReplyId is null || link.ReplyId == poll.Transport,
        UtmDocumentKind.Ticket => poll.Transport is { } transport && link.ReplyId == transport,
        _ => false
    };

    private async Task<bool> ApplyTicketAsync(UtmConnection source, UtmLink link, byte[] document, CancellationToken token)
    {
        UtmActTicket? ticket;
        try
        {
            ticket = UtmWaybillAct.ReadTicket(document, source.ParticipantId, link.ReplyId);
        }
        catch (XmlException)
        {
            return false;
        }
        return ticket is not null && await store.ApplyActTicketAsync(source, ticket, document, token);
    }

    private async Task<bool> ApplySupplierReplyAsync(UtmConnection source, byte[] document, CancellationToken token)
    {
        UtmSupplierReply? reply;
        try
        {
            reply = UtmWaybillAct.ReadSupplierReply(document);
        }
        catch (XmlException)
        {
            return false;
        }
        return reply is not null && await store.ApplySupplierReplyAsync(source, reply, document, token);
    }

    private async Task<bool> ApplyWriteOffTicketAsync(UtmConnection source, UtmLink link, byte[] document, CancellationToken token)
    {
        UtmActTicket? ticket;
        try
        {
            ticket = UtmWaybillAct.ReadTicket(document, source.ParticipantId, link.ReplyId, UtmWriteOff.DocumentType);
        }
        catch (XmlException)
        {
            return false;
        }
        return ticket is not null && await store.ApplyWriteOffTicketAsync(source, ticket, document, token);
    }

    private async Task<AdapterResult> SendWriteOffAsync(AdapterRequest request, CancellationToken token)
    {
        SubmitEgaisWriteOffRequest command;
        try
        {
            command = SubmitEgaisWriteOffRequest.Parser.ParseFrom(request.Payload.Span);
        }
        catch (InvalidProtocolBufferException)
        {
            return new AdapterResult(IntegrationOutcome.Rejected, "invalid-write-off-request");
        }
        if (command.Id != request.Id.ToString() || sources.Find(command.Connection) is not { } source
            || await store.PrepareWriteOffAsync(source, request.Id, token) is not { } dispatch)
        {
            return new AdapterResult(IntegrationOutcome.Rejected, "unknown-write-off");
        }
        if (!dispatch.Send && dispatch.Act.Status != EgaisWriteOffStatus.Queued)
        {
            return dispatch.Act.Status == EgaisWriteOffStatus.NeedsReview
                ? new AdapterResult(IntegrationOutcome.NeedsReview, dispatch.Act.StatusCode)
                : new AdapterResult(IntegrationOutcome.Succeeded, "write-off-delivery-recorded");
        }
        var transport = dispatch.Send ? await SubmitDocumentAsync(source, request.Id, UtmWriteOff.DocumentType, dispatch.Xml, token) : null;
        var code = await store.RecordWriteOffDispatchAsync(source, request.Id, transport, token);
        return code == "utm-submitted" ? new AdapterResult(IntegrationOutcome.Succeeded, "write-off-delivery-recorded")
            : new AdapterResult(IntegrationOutcome.NeedsReview, code);
    }

    private async Task<AdapterResult> SendActAsync(AdapterRequest request, CancellationToken token)
    {
        SubmitEgaisActRequest command;
        try
        {
            command = SubmitEgaisActRequest.Parser.ParseFrom(request.Payload.Span);
        }
        catch (InvalidProtocolBufferException)
        {
            return new AdapterResult(IntegrationOutcome.Rejected, "invalid-waybill-act-request");
        }
        if (command.Id != request.Id.ToString() || sources.Find(command.Connection) is not { } source
            || await store.PrepareActAsync(source, request.Id, token) is not { } dispatch)
        {
            return new AdapterResult(IntegrationOutcome.Rejected, "unknown-waybill-act");
        }
        if (!dispatch.Send)
        {
            if (dispatch.Act.Status == EgaisActStatus.Queued)
            {
                await store.UpdateActDispatchAsync(source, request.Id, null, token);
                return new AdapterResult(IntegrationOutcome.NeedsReview, "utm-outcome-unknown");
            }
            return dispatch.Act.Status == EgaisActStatus.NeedsReview
                ? new AdapterResult(IntegrationOutcome.NeedsReview, dispatch.Act.StatusCode)
                : new AdapterResult(IntegrationOutcome.Succeeded, "act-delivery-recorded");
        }

        var transport = await SubmitDocumentAsync(source, request.Id, "WayBillAct_v4", dispatch.Xml, token);
        var status = await store.UpdateActDispatchAsync(source, request.Id, transport, token);
        return status == "utm-submitted" ? new AdapterResult(IntegrationOutcome.Succeeded, "act-delivery-recorded")
            : new AdapterResult(IntegrationOutcome.NeedsReview, status);
    }

    private async Task<AdapterResult> SendRegisterQueryAsync(AdapterRequest request, CancellationToken token)
    {
        UtmRegisterCommand command;
        try
        {
            command = UtmRegisterCommand.Parser.ParseFrom(request.Payload.Span);
        }
        catch (InvalidProtocolBufferException)
        {
            return new AdapterResult(IntegrationOutcome.Rejected, "invalid-register-query");
        }
        if (sources.Find(command.Connection) is not { } source || source.ParticipantId != command.ParticipantId
            || await store.PrepareRegisterAsync(source, request.Id, token) is not { } dispatch)
        {
            return new AdapterResult(IntegrationOutcome.Rejected, "unknown-register-query");
        }
        if (dispatch.Transport is not null)
        {
            return new AdapterResult(IntegrationOutcome.Succeeded, "register-delivery-recorded");
        }
        if (dispatch.Send && await SubmitDocumentAsync(source, request.Id, "QueryRests_v2",
                UtmRegisterXml.WriteRequest(source.ParticipantId), token) is { } transport
            && await store.RecordRegisterTransportAsync(source, request.Id, transport, token))
        {
            return new AdapterResult(IntegrationOutcome.Succeeded, "register-delivery-recorded");
        }
        return new AdapterResult(IntegrationOutcome.NeedsReview, "utm-register-outcome-unknown");
    }

    private static bool IsRegisterRejection(UtmConnection source, Guid transport, byte[] document)
    {
        try
        {
            return UtmRegisterXml.IsRejection(document, source, transport);
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private async Task<bool> ApplyRegisterReplyAsync(UtmConnection source, Guid? replyId, byte[] document, CancellationToken token)
    {
        UtmRegisterReply? reply;
        try
        {
            reply = UtmRegisterXml.ReadReply(document, source);
        }
        catch (Exception problem) when (problem is XmlException or InvalidDataException or FormatException or ArgumentException)
        {
            return replyId is not null
                && await store.ApplyRegisterEvidenceAsync(source, replyId, document, null, "invalid-register-reply", token);
        }
        return reply is not null && await store.ApplyRegisterEvidenceAsync(source, replyId, document, reply, "", token);
    }

    private async Task<Guid?> SubmitDocumentAsync(UtmConnection source, Guid id, string documentType, byte[] document, CancellationToken token)
    {
        try
        {
            using var client = clients.CreateClient(AdapterName);
            using var multipart = new MultipartFormDataContent();
            using var xml = new ByteArrayContent(document);
            xml.Headers.ContentType = new MediaTypeHeaderValue("application/xml");
            multipart.Add(xml, "xml_file", $"{id:N}.xml");
            using var post = new HttpRequestMessage(HttpMethod.Post, new Uri(source.BaseAddress, "opt/in/" + documentType)) { Content = multipart };
            using var response = await client.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            return UtmWaybillAct.ReadSubmission(await ReadBytesAsync(response, MaxListBytes, token));
        }
        catch (Exception problem) when (problem is HttpRequestException or IOException or InvalidDataException or XmlException)
        {
            // A POST with a lost response may have reached UTM.
            return null;
        }
    }

    private static async Task<byte[]> ReadBytesAsync(HttpClient client, Uri address, int maxBytes, CancellationToken token)
    {
        using var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        return await ReadBytesAsync(response, maxBytes, token);
    }

    internal static async Task<byte[]> ReadBytesAsync(HttpResponseMessage response, int maxBytes, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > maxBytes)
        {
            throw new InvalidDataException();
        }

        await using var input = await response.Content.ReadAsStreamAsync(token);
        using var output = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            int count;
            while ((count = await input.ReadAsync(buffer.AsMemory(0, 8192), token)) != 0)
            {
                if (output.Length + count > maxBytes)
                {
                    throw new InvalidDataException();
                }
                output.Write(buffer, 0, count);
            }
            return output.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

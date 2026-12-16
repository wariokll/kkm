using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Retail.Inventory;

namespace Retail.Server.Integrations.Marking;

internal sealed record GisMtWriteOffPayload(string Group, string Inn, byte[] Document, byte[] Signature, byte[] Selection,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DocumentType = null)
{
    internal string Type => DocumentType ?? GisMtWriteOffAdapter.UnitDocumentType;
}

internal sealed class GisMtWriteOffAdapter(GisMtConnection connection, IInventoryMarkingWriteOffs inventory)
    : IIntegrationAdapter
{
    public const string AdapterName = "gis-mt";
    public const string Operation = "write-off";
    public const string UnitDocumentType = "LK_RECEIPT";
    public const string BatchDocumentType = "LK_GTIN_RECEIPT";

    public string Inn => connection.Inn;
    public bool Available => connection.Available;
    public string Name => AdapterName;
    public bool Supports(string operation) => Available && operation == Operation;

    public async Task<AdapterResult> ExecuteAsync(AdapterRequest request, CancellationToken token)
    {
        var saved = await inventory.ReadDispatchAsync(request.Id, token);
        if (saved.Accepted is { } finished)
        {
            return Final(finished);
        }
        if (request.Secret is not { Length: > 0 } secret)
        {
            return new AdapterResult(IntegrationOutcome.NeedsReview, "gis-mt-token-unavailable");
        }
        var payload = JsonSerializer.Deserialize<GisMtWriteOffPayload>(request.Payload.Span)
            ?? throw new InvalidDataException("A GIS MT write-off payload was not saved.");
        using var client = connection.CreateClient();
        if (saved.ExternalId is { } externalId)
        {
            var status = await ReadStatusAsync(client, payload, externalId, secret, token);
            if (status is null)
            {
                return new AdapterResult(IntegrationOutcome.Retry, "gis-mt-awaiting-result");
            }
            if (status is "CHECKED_OK" or "CHECKED_NOT_OK" or "PARSE_ERROR")
            {
                var accepted = status == "CHECKED_OK";
                await inventory.FinishAsync(request.Id, accepted, token);
                return Final(accepted);
            }
            return status is "IN_PROGRESS" or "ACCEPTED" or "WAIT_ACCEPTANCE" or "IN_PROCESSING"
                ? new AdapterResult(IntegrationOutcome.Retry, "gis-mt-processing")
                : new AdapterResult(IntegrationOutcome.NeedsReview, "gis-mt-unrecognized-result");
        }
        if (saved.Started || !await inventory.BeginDispatchAsync(request.Id, token))
        {
            return new AdapterResult(IntegrationOutcome.NeedsReview, "gis-mt-creation-uncertain");
        }

        using var message = connection.Authorized(HttpMethod.Post, $"/api/v3/true-api/lk/documents/create?pg={payload.Group}", secret);
        message.Content = JsonContent.Create(new
        {
            type = payload.Type, document_format = "MANUAL", product_document = payload.Document, signature = payload.Signature
        });
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            await inventory.FinishAsync(request.Id, false, token);
            return Final(accepted: false);
        }
        if (!response.IsSuccessStatusCode)
        {
            return new AdapterResult(IntegrationOutcome.NeedsReview, "gis-mt-creation-uncertain");
        }
        await response.Content.LoadIntoBufferAsync(4096, token);
        var identifier = (await response.Content.ReadAsStringAsync(token)).Trim();
        if (!Guid.TryParseExact(identifier.Trim('"'), "D", out var created) || created == Guid.Empty)
        {
            return new AdapterResult(IntegrationOutcome.NeedsReview, "gis-mt-creation-uncertain");
        }
        await inventory.BindDocumentAsync(request.Id, created, token);
        return new AdapterResult(IntegrationOutcome.Retry, "gis-mt-awaiting-result");
    }

    private async Task<string?> ReadStatusAsync(HttpClient client, GisMtWriteOffPayload payload, Guid id, string secret,
        CancellationToken token)
    {
        using var message = connection.Authorized(HttpMethod.Get,
            $"/api/v4/true-api/doc/list?pg={payload.Group}&number={id:D}&documentType={payload.Type}&senderInn={payload.Inn}", secret);
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(32_768, token);
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        if (!json.RootElement.TryGetProperty("results", out var rows) || rows.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("GIS MT returned no document result list.");
        }
        if (rows.GetArrayLength() == 0)
        {
            return null;
        }
        if (rows.GetArrayLength() != 1 || rows[0].ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("GIS MT returned an ambiguous document result.");
        }
        var row = rows[0];
        if (!MatchesDocument(row, payload, id))
        {
            throw new InvalidDataException("GIS MT returned a document for a different operation or participant.");
        }
        return row.GetProperty("status").GetString() ?? throw new InvalidDataException("GIS MT returned no document status.");
    }

    public async Task ReconcileAsync(Guid id, Guid? candidate, GisMtWriteOffPayload payload, string secret, CancellationToken token)
    {
        var saved = await inventory.ReadDispatchAsync(id, token);
        if (saved.Accepted.HasValue)
        {
            return;
        }
        if (!saved.Started || candidate.HasValue && saved.ExternalId.HasValue && candidate != saved.ExternalId
            || (saved.ExternalId ?? candidate) is not { } externalId)
        {
            throw IntegrationStore.Failure(Grpc.Core.StatusCode.FailedPrecondition, "Provide the external document for the attempted write-off.");
        }
        using var client = connection.CreateClient();
        if (saved.ExternalId is null)
        {
            using var message = connection.Authorized(HttpMethod.Get, $"/api/v4/true-api/doc/{externalId:D}/info?pg={payload.Group}&body=true", secret);
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw IntegrationStore.Failure(Grpc.Core.StatusCode.NotFound, "GIS MT has no document with this identifier.");
            }
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(65_536, token);
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            using var expected = JsonDocument.Parse(payload.Document);
            if (json.RootElement.ValueKind != JsonValueKind.Array || json.RootElement.GetArrayLength() != 1
                || !MatchesDocument(json.RootElement[0], payload, externalId)
                || !json.RootElement[0].TryGetProperty("body", out var body)
                || !JsonElement.DeepEquals(expected.RootElement, body))
            {
                throw IntegrationStore.Failure(Grpc.Core.StatusCode.FailedPrecondition,
                    "The GIS MT document does not match the originally signed write-off.");
            }
            await inventory.BindDocumentAsync(id, externalId, token);
        }
        var status = await ReadStatusAsync(client, payload, externalId, secret, token);
        if (status is "CHECKED_OK" or "CHECKED_NOT_OK" or "PARSE_ERROR")
        {
            await inventory.FinishAsync(id, status == "CHECKED_OK", token);
        }
    }

    private static bool MatchesDocument(JsonElement row, GisMtWriteOffPayload payload, Guid id) =>
        row.ValueKind == JsonValueKind.Object
        && row.TryGetProperty("number", out var number) && number.ValueKind == JsonValueKind.String
        && Guid.TryParseExact(number.GetString(), "D", out var returned) && returned == id
        && row.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == payload.Type
        && row.TryGetProperty("senderInn", out var sender) && sender.ValueKind == JsonValueKind.String && sender.GetString() == payload.Inn
        && row.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.False;

    private static AdapterResult Final(bool accepted) => accepted
        ? new AdapterResult(IntegrationOutcome.Succeeded, "gis-mt-accepted")
        : new AdapterResult(IntegrationOutcome.Rejected, "gis-mt-rejected");

}

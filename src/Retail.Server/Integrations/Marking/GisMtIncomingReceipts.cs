using System.Globalization;
using System.Net;
using System.Text.Json;
using Grpc.Core;
using Retail.Marking;
using Retail.Marking.V1;
using static Retail.Server.Integrations.IntegrationStore;

namespace Retail.Server.Integrations.Marking;

internal sealed class GisMtIncomingReceipts(GisMtConnection connection, IIntegrationSecrets secrets)
{
    public const int MaximumPackages = 1000;

    public static string ValidateSource(ReadMarkingReceiptRequest request)
    {
        var id = request.ExternalDocumentId;
        if (id.Length is < 1 or > 255 || !char.IsAsciiLetterOrDigit(id[0])
            || id.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-')))
        {
            throw Failure(StatusCode.InvalidArgument, "Provide the GIS MT document identifier.");
        }
        return GisMtConnection.Group(request.ProductGroup)
            ?? throw Failure(StatusCode.InvalidArgument, "Receipt supports milk and packaged water.");
    }

    public async Task<MarkingIncomingReceipt> ReadAsync(ReadMarkingReceiptRequest request, CancellationToken token)
    {
        var group = ValidateSource(request);
        if (!connection.Available || connection.ReceiptSecretReference.Length == 0
            || secrets.Get(connection.ReceiptSecretReference) is not { Length: > 0 } secret)
        {
            throw Failure(StatusCode.FailedPrecondition, "Configure the GIS MT receipt connection and read token.");
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        using var client = connection.CreateClient();
        using var message = connection.Authorized(HttpMethod.Get,
            $"/api/v4/true-api/doc/{request.ExternalDocumentId}/info?pg={group}&body=true&limit={MaximumPackages}", secret);
        try
        {
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw Failure(StatusCode.NotFound, "GIS MT has no document with this identifier.");
            }
            using var json = await ReadJsonAsync(response, limit.Token);
            var receipt = Parse(json.RootElement, request, group);
            if (group == "milk" && receipt.Positions.Any(position => position.UnlistedPackages > 0))
            {
                await ReadBatchesAsync(client, receipt, secret, limit.Token);
            }
            return receipt;
        }
        catch (Exception problem) when (problem is HttpRequestException or JsonException or InvalidDataException
            or KeyNotFoundException or InvalidOperationException || problem is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw Failure(StatusCode.Unavailable, "GIS MT did not return verifiable UTD data.");
        }
    }

    public static bool IsProductionBatch(string number, string gtin) =>
        number.Length is >= 21 and <= 32 && number.StartsWith(gtin, StringComparison.Ordinal)
        && number.AsSpan(14, 6).IndexOfAnyExceptInRange('0', '9') < 0
        && number[20..].All(character => char.IsAsciiLetterOrDigit(character) || character is '/' or '.' or ',' or '-');

    private async Task ReadBatchesAsync(HttpClient client, MarkingIncomingReceipt receipt, string secret, CancellationToken token)
    {
        var expected = receipt.Positions.Where(position => position.UnlistedPackages > 0).GroupBy(position => position.Gtin)
            .ToDictionary(group => group.Key, group => group.Sum(position => position.UnlistedPackages), StringComparer.Ordinal);
        var actual = new Dictionary<(string Gtin, string Batch), long>();
        var remaining = new Dictionary<string, long>(expected, StringComparer.Ordinal);
        const int pageSize = 1000;
        for (var page = 0; ; page++)
        {
            using var request = connection.Authorized(HttpMethod.Post, "/api/v3/true-api/warehouse/operations", secret);
            request.Content = JsonContent.Create(new
            {
                docDateTimeInterval = new { from = receipt.InvoiceDate, to = receipt.InvoiceDate },
                gtins = expected.Keys.ToArray(), pagination = new { page, perPage = pageSize },
                customGroupBy = new[] { "partNumber" }
            });
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            using var json = await ReadJsonAsync(response, token);
            var result = json.RootElement;
            var pagination = result.GetProperty("pagination");
            var operations = result.GetProperty("operations");
            var lastPage = pagination.GetProperty("isLastPage").GetBoolean();
            if (result.GetProperty("code").GetInt32() != 0 || pagination.GetProperty("page").GetInt32() != page
                || pagination.GetProperty("perPage").GetInt32() != pageSize || operations.ValueKind != JsonValueKind.Array
                || operations.GetArrayLength() > pageSize || !lastPage && operations.GetArrayLength() == 0)
            {
                throw new InvalidDataException("Invalid GIS MT warehouse operations page.");
            }
            foreach (var operation in operations.EnumerateArray())
            {
                var gtin = operation.GetProperty("gtin").GetString();
                if (operation.GetProperty("docId").GetString() != receipt.ExternalDocumentId
                    || gtin is null || !remaining.TryGetValue(gtin, out var quantityLeft))
                {
                    continue;
                }
                var quantity = operation.GetProperty("quantity").GetInt64();
                var batch = operation.TryGetProperty("partNumber", out var number) ? number.GetString() ?? "" : "";
                if (operation.GetProperty("docType").GetString() != "UNIVERSAL_TRANSFER_DOCUMENT"
                    || operation.GetProperty("inn").GetString() != connection.Inn
                    || operation.GetProperty("rinn").GetString() != connection.Inn
                    || operation.GetProperty("sinn").GetString() != receipt.SupplierInn
                    || !operation.GetProperty("productGroups").EnumerateArray().Any(item => item.GetInt32() == receipt.ProductGroup)
                    || quantity <= 0 || quantity > quantityLeft || batch.Length != 0 && !IsProductionBatch(batch, gtin))
                {
                    throw Failure(StatusCode.FailedPrecondition, "GIS MT warehouse operations disagree with this UTD.");
                }
                remaining[gtin] = quantityLeft - quantity;
                var key = (gtin, batch);
                actual[key] = actual.GetValueOrDefault(key) + quantity;
            }
            if (lastPage)
            {
                break;
            }
        }
        if (remaining.Values.Any(quantity => quantity != 0))
        {
            throw Failure(StatusCode.FailedPrecondition, "GIS MT has not confirmed the full quantities by production batch.");
        }
        receipt.Batches.AddRange(actual.OrderBy(entry => entry.Key.Gtin, StringComparer.Ordinal)
            .ThenBy(entry => entry.Key.Batch, StringComparer.Ordinal).Select(entry => new MarkingIncomingBatch
            {
                Gtin = entry.Key.Gtin, ProductionBatchNumber = entry.Key.Batch, Packages = entry.Value
            }));
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(1024 * 1024, token);
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        return await JsonDocument.ParseAsync(stream, cancellationToken: token);
    }

    private MarkingIncomingReceipt Parse(JsonElement result, ReadMarkingReceiptRequest request, string group)
    {
        if (result.ValueKind != JsonValueKind.Array || result.GetArrayLength() != 1)
        {
            throw new InvalidDataException("Expected one GIS MT document.");
        }
        var document = result[0];
        if (document.GetProperty("number").GetString() != request.ExternalDocumentId
            || document.GetProperty("receiverInn").GetString() != connection.Inn
            || document.GetProperty("input").ValueKind != JsonValueKind.True)
        {
            throw Failure(StatusCode.FailedPrecondition, "The UTD must be an incoming document for this participant.");
        }
        if (document.GetProperty("type").GetString() != "UNIVERSAL_TRANSFER_DOCUMENT"
            || document.GetProperty("status").GetString() != "CHECKED_OK")
        {
            throw Failure(StatusCode.FailedPrecondition, "The incoming UTD must be successfully processed.");
        }
        var groups = document.GetProperty("productGroup");
        if (groups.ValueKind != JsonValueKind.Array || groups.GetArrayLength() != 1 || groups[0].GetString() != group)
        {
            throw Failure(StatusCode.FailedPrecondition, "The UTD must contain one supported marking group.");
        }
        var body = document.GetProperty("body");
        var acceptance = body.TryGetProperty("acceptanceCode", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        if (acceptance != "1")
        {
            throw Failure(StatusCode.FailedPrecondition, "The UTD must be accepted without discrepancies.");
        }
        var inn = document.GetProperty("senderInn").GetString();
        var invoice = body.GetProperty("upd").GetString();
        if (inn is null || inn.Length is not (10 or 12) || !inn.All(char.IsAsciiDigit) || string.IsNullOrWhiteSpace(invoice)
            || !body.GetProperty("updDate").TryGetDateTimeOffset(out var date))
        {
            throw new InvalidDataException("The UTD header was incomplete.");
        }
        var products = body.GetProperty("products");
        if (products.ValueKind != JsonValueKind.Array || products.GetArrayLength() == 0
            || body.GetProperty("productsTotal").GetInt32() != products.GetArrayLength())
        {
            throw Failure(StatusCode.FailedPrecondition, "The full list of supplied codes must be present in the UTD.");
        }

        var rows = new Dictionary<(int Line, string Gtin), MarkingIncomingPosition>();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        var total = 0L;
        foreach (var product in products.EnumerateArray())
        {
            var line = product.GetProperty("strNum").GetInt32();
            if (line <= 0)
            {
                throw new InvalidDataException("The UTD line number was invalid.");
            }
            var codeType = product.GetProperty("codeType").GetString();
            string gtin;
            string? identity = null;
            var quantity = 1L;
            if (codeType == "EXEMPLARY" && product.GetProperty("code").GetString() is { } code
                && MarkingDataMatrix.TryGetGtin(code, out gtin))
            {
                identity = MarkingDataMatrix.Identity(code);
                if (!identities.Add(identity))
                {
                    throw Failure(StatusCode.FailedPrecondition, "The same marking code appears twice in the UTD.");
                }
            }
            else if (codeType == "OSU" && product.GetProperty("gtin").GetString() is { Length: 14 } raw
                && raw.All(char.IsAsciiDigit) && long.TryParse(product.GetProperty("quantity").GetString(),
                    NumberStyles.None, CultureInfo.InvariantCulture, out quantity) && quantity > 0)
            {
                gtin = raw;
            }
            else
            {
                throw Failure(StatusCode.FailedPrecondition, "The UTD contains an unsupported packaging or accounting format.");
            }
            if (quantity > MaximumPackages - total)
            {
                throw Failure(StatusCode.FailedPrecondition, "The UTD has more packages than this receipt endpoint supports.");
            }
            total += quantity;
            var key = (line, gtin);
            if (!rows.TryGetValue(key, out var row))
            {
                row = new MarkingIncomingPosition { LineNumber = line, Gtin = gtin };
                rows.Add(key, row);
            }
            if (identity is null)
            {
                row.UnlistedPackages += quantity;
            }
            else
            {
                row.Identities.Add(identity);
            }
        }
        var receipt = new MarkingIncomingReceipt
        {
            ExternalDocumentId = request.ExternalDocumentId, ProductGroup = request.ProductGroup, SupplierInn = inn,
            InvoiceNumber = invoice, InvoiceDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        };
        receipt.Positions.AddRange(rows.Values.OrderBy(row => row.LineNumber).ThenBy(row => row.Gtin, StringComparer.Ordinal));
        return receipt;
    }
}

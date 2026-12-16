using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Grpc.Core;
using Retail.Inventory;
using Retail.Inventory.V1;
using Retail.Marking.V1;

namespace Retail.Server.Integrations.Marking;

internal sealed record PiotScan(string DataMatrix, int ProductGroup);

internal sealed class PiotCodeCheck : IRegisterMarkingCheck
{
    public const string ClientName = "marking-piot";
    private const int MaximumResponseBytes = 256 * 1024;
    private readonly IHttpClientFactory clients;
    private readonly Uri? endpoint;
    private readonly TimeZoneInfo? storeTimeZone;
    private readonly PiotSettings settings;

    public PiotCodeCheck(IHttpClientFactory clients, IConfiguration configuration)
    {
        this.clients = clients;
        settings = configuration.GetSection("Integrations:Piot").Get<PiotSettings>() ?? new();
        if (Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var address)
            && address.AbsolutePath == "/" && address.UserInfo.Length == 0
            && address.Query.Length == 0 && address.Fragment.Length == 0
            && (address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback
                && configuration.GetValue("Integrations:EnableEmulator", false))))
        {
            endpoint = new Uri(address, "/api/v3/codes/check");
        }

        if (!string.IsNullOrWhiteSpace(settings.StoreTimeZone)
            && TimeZoneInfo.TryFindSystemTimeZoneById(settings.StoreTimeZone, out var configuredTimeZone))
        {
            storeTimeZone = configuredTimeZone;
        }
    }

    public async Task<CheckMarkingCodesReply> CheckAsync(IReadOnlyList<PiotScan> codes, CancellationToken token)
    {
        var indexByCode = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < codes.Count; index++)
        {
            indexByCode.Add(codes[index].DataMatrix, index);
        }

        if (endpoint is null || storeTimeZone is null || string.IsNullOrWhiteSpace(settings.ClientName)
            || string.IsNullOrWhiteSpace(settings.ClientVersion) || !Guid.TryParse(settings.ClientId, out var clientId)
            || clientId == Guid.Empty || string.IsNullOrWhiteSpace(settings.ClientToken)
            || settings.TimeoutMilliseconds is < 1 or > 30_000)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "TS Piot connection is not configured."));
        }

        if (codes.Any(scan => !settings.Groups.ContainsKey(scan.ProductGroup)))
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "No check policy for this product group."));
        }

        var request = new PiotRequest(
            codes.Select(scan => new PiotRequestCode(Convert.ToBase64String(Encoding.ASCII.GetBytes(scan.DataMatrix)),
                scan.ProductGroup)).ToArray(),
            new PiotClientInfo(settings.ClientName, settings.ClientVersion, settings.ClientId, settings.ClientToken,
                settings.LastKey));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(settings.TimeoutMilliseconds);
        using var client = clients.CreateClient(ClientName);
        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(request) };
        try
        {
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw Unavailable("TS Piot refused the check or is unavailable.");
            }

            await response.Content.LoadIntoBufferAsync(MaximumResponseBytes, deadline.Token);
            var body = await response.Content.ReadFromJsonAsync<PiotResponse>(cancellationToken: deadline.Token);
            var localTime = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, storeTimeZone).DateTime;
            return Map(codes, indexByCode, body, localTime);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw Unavailable("TS Piot check timed out.");
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or IOException)
        {
            throw Unavailable("TS Piot response could not be read.");
        }
    }

    public async Task<PrepareMarkedSaleReply> CheckForCheckoutAsync(IReadOnlyList<RegisterMarkingItem> items,
        CancellationToken token)
    {
        var result = new PrepareMarkedSaleReply();
        foreach (var batch in items.Chunk(32))
        {
            var checkedCodes = await CheckAsync(batch.Select(item => new PiotScan(item.Scan.DataMatrix, item.ProductGroup))
                .ToArray(), token);
            for (var index = 0; index < batch.Length; index++)
            {
                var check = checkedCodes.Checks[index];
                if (check.Status != MarkingCheckStatus.Passed)
                {
                    return new PrepareMarkedSaleReply { RejectionReason = check.Reason };
                }

                result.Marks.Add(new RegisterMarkingEvidence
                {
                    Scan = batch[index].Scan, ProductGroup = check.ProductGroup, RequestId = check.RequestId,
                    RequestTimestampMilliseconds = check.RequestTimestampMilliseconds
                });
            }
        }

        return result;
    }

    private CheckMarkingCodesReply Map(IReadOnlyList<PiotScan> scans, Dictionary<string, int> indexByCode,
        PiotResponse? response, DateTime localTime)
    {
        if (response?.CodesResponse is not { Length: > 0 } batches)
        {
            throw Unavailable("TS Piot did not return results.");
        }

        var checks = new MarkingCodeCheck?[scans.Count];
        foreach (var batch in batches)
        {
            if (batch is not { Code: 0, IsCheckedOffline: false, Codes.Length: > 0, ReqTimestamp: > 0 }
                || !Guid.TryParse(batch.ReqId, out var requestId) || requestId == Guid.Empty)
            {
                throw Unavailable("TS Piot did not return an online result with verification details.");
            }

            foreach (var code in batch.Codes)
            {
                if (code?.Cis is not { } cis || !indexByCode.TryGetValue(cis, out var index) || checks[index] is not null)
                {
                    throw Unavailable("TS Piot returned an extra or duplicate code.");
                }

                var scan = scans[index];
                var reason = RejectionReason(scan, code, settings.Groups[scan.ProductGroup], localTime);
                checks[index] = new MarkingCodeCheck
                {
                    Status = reason.Length == 0 ? MarkingCheckStatus.Passed : MarkingCheckStatus.Rejected,
                    Reason = reason,
                    RequestId = requestId.ToString(),
                    RequestTimestampMilliseconds = batch.ReqTimestamp.Value,
                    ProductGroup = scan.ProductGroup
                };
            }
        }

        var result = new CheckMarkingCodesReply();
        foreach (var check in checks)
        {
            result.Checks.Add(check ?? throw Unavailable("TS Piot omitted a requested code."));
        }

        return result;
    }

    private static string RejectionReason(PiotScan scan, PiotResponseCode code, GroupPolicy policy, DateTime localTime)
    {
        var denial = code switch
        {
            { IsBlocked: true } => "blocked",
            { Valid: false } => "invalid",
            { Found: false } => "not-found",
            { Verified: false } => "verification-failed",
            { Sold: true } => "sold",
            { Utilised: false } => "not-applied",
            { Realizable: false } => "not-in-circulation",
            { IsOwner: false } when policy.RequireOwner => "owner-mismatch",
            { ExpireDate: { } expiration } when expiration.DateTime <= localTime => "expired",
            _ => ""
        };
        if (denial.Length > 0)
        {
            return denial;
        }

        if (code is not { Found: true, Valid: true, Verified: true, Realizable: true, Utilised: true,
                Sold: false, IsBlocked: false, Gtin: not null, GroupIds.Length: > 0 }
            || code.ErrorCode is not (null or 0) || code.GrayZone == true
            || (policy.RequireExpiration && code.ExpireDate is null) || (policy.RequireOwner && code.IsOwner is null))
        {
            throw Unavailable("TS Piot returned incomplete verification details.");
        }

        if (!scan.DataMatrix.AsSpan(2, 14).SequenceEqual(code.Gtin))
        {
            throw Unavailable("TS Piot returned a GTIN that differs from the scan.");
        }

        return code.GroupIds.Contains(scan.ProductGroup) ? "" : "product-group-mismatch";
    }

    private static RpcException Unavailable(string reason) => new(new Status(StatusCode.Unavailable, reason));

    private sealed class PiotSettings
    {
        public string BaseUrl { get; set; } = "";
        public string StoreTimeZone { get; set; } = "";
        public string ClientName { get; set; } = "";
        public string ClientVersion { get; set; } = "";
        public string ClientId { get; set; } = "";
        public string ClientToken { get; set; } = "";
        public string? LastKey { get; set; }
        public int TimeoutMilliseconds { get; set; } = 3000;
        public Dictionary<int, GroupPolicy> Groups { get; set; } = [];
    }

    private sealed class GroupPolicy
    {
        public bool RequireExpiration { get; set; }
        public bool RequireOwner { get; set; }
    }

    private sealed record PiotRequest(PiotRequestCode[] Codes,
        [property: JsonPropertyName("client_info")] PiotClientInfo ClientInfo);

    private sealed record PiotRequestCode(string Cis, int Pg);

    private sealed record PiotClientInfo(string Name, string Version, string Id, string Token,
        [property: JsonPropertyName("lastkey"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LastKey);

    private sealed record PiotResponse(PiotBatch?[]? CodesResponse);

    private sealed record PiotBatch(int? Code, PiotResponseCode?[]? Codes, string? ReqId, long? ReqTimestamp,
        bool? IsCheckedOffline);

    private sealed record PiotResponseCode(string? Cis, bool? Found, bool? Valid, bool? Verified, bool? Realizable,
        bool? Utilised, bool? Sold, bool? IsBlocked, bool? IsOwner, int? ErrorCode, bool? GrayZone,
        string? Gtin, int[]? GroupIds, DateTimeOffset? ExpireDate);
}

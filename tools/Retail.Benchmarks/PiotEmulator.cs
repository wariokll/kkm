using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

internal sealed class PiotEmulator(IReadOnlyDictionary<string, int> groupsByGtin)
{
    private int calls;
    private int retryCalls;
    private int payRetryCalls;
    private int payBlockedCalls;
    private readonly ConcurrentDictionary<string, byte> soldCodes = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource lateRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource releaseLateResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource pendingCheckout = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource releaseCheckout = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Calls => Volatile.Read(ref calls);
    public Task LateRequest => lateRequest.Task;
    public Task PendingCheckout => pendingCheckout.Task;

    public void ReleaseLateResponse() => releaseLateResponse.TrySetResult();
    public void ReleaseCheckout() => releaseCheckout.TrySetResult();

    public void RecordSale(string code) => soldCodes.TryAdd(code, 0);

    public void RecordReturn(string code) => soldCodes.TryRemove(code, out _);

    public static string Scan(string gtin, string serial) => $"01{gtin}21{serial}\u001d93TEST";

    public WebApplication CreateHost(int port)
    {
        var host = WebApplication.CreateSlimBuilder();
        host.Logging.ClearProviders();
        host.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, port));
        var app = host.Build();
        app.MapPost("/api/v3/codes/check", CheckAsync);
        return app;
    }

    private async Task<IResult> CheckAsync(EmulatorRequest request, CancellationToken token)
    {
        Interlocked.Increment(ref calls);
        if (request.ClientInfo is not
            {
                Name: "Retail test",
                Version: "0.1.0",
                Id: "20d15a2e-6cc3-4ee8-a6c4-e1e20dfd5005",
                Token: "piot-fixture-only"
            })
        {
            return Results.Unauthorized();
        }

        var items = request.Codes.Select(code =>
        {
            var scan = Encoding.UTF8.GetString(Convert.FromBase64String(code.Cis));
            var gtin = scan.Substring(2, 14);
            var serial = scan[18..].Split('\u001d', 2)[0];
            return (Scan: scan, Gtin: gtin, Serial: serial, Group: code.Pg);
        }).ToArray();
        if (items.Any(item => item.Scan != Scan(item.Gtin, item.Serial)
                || !groupsByGtin.TryGetValue(item.Gtin, out var group) || item.Group != group))
        {
            return Results.BadRequest();
        }
        if (items.Any(item => item.Serial == "busy-on-pay") && Interlocked.Increment(ref payRetryCalls) == 2)
        {
            return Results.StatusCode(503);
        }
        if (items.Any(item => item.Serial == "cancel-overlap"))
        {
            pendingCheckout.TrySetResult();
            await releaseCheckout.Task.WaitAsync(token);
        }

        var single = items.Length == 1 ? items[0].Serial : "";
        switch (single)
        {
            case "busy":
                return Results.StatusCode(503);
            case "retry" when Interlocked.Increment(ref retryCalls) == 1:
                return Results.StatusCode(503);
            case "maintenance":
                return Results.StatusCode(203);
            case "slow":
                await Task.Delay(TimeSpan.FromSeconds(8), token);
                break;
            case "late":
                lateRequest.TrySetResult();
                await releaseLateResponse.Task.WaitAsync(token);
                break;
            case "bad-json":
                return Results.Text("{", "application/json");
            case "oversize":
                return Results.Text(new string(' ', 300 * 1024), "application/json");
        }

        var results = items.Where(item => item.Serial != "missing-row").Reverse().Select(item => new
        {
            cis = item.Serial == "different-code" ? Scan(item.Gtin, "substituted") : item.Scan,
            found = item.Serial != "unknown",
            valid = item.Serial != "invalid",
            verified = item.Serial == "missing-verified" ? (bool?)null : item.Serial != "unverified",
            realizable = item.Serial != "not-in-circulation",
            utilised = item.Serial != "not-applied",
            isBlocked = item.Serial == "blocked"
                || item.Serial == "blocked-on-pay" && Interlocked.Increment(ref payBlockedCalls) > 1,
            sold = item.Serial == "sold" || soldCodes.ContainsKey(item.Scan),
            isOwner = item.Serial != "wrong-owner",
            expireDate = item.Serial == "expired" ? "2000-01-01T00:00:00.000Z"
                : item.Serial == "without-date" ? null : "2099-12-31T23:59:59.000Z",
            errorCode = item.Serial == "remote-error" ? 5000 : 0,
            gtin = item.Serial == "different-gtin" ? "00000000000000" : item.Gtin,
            groupIds = new[] { item.Serial == "wrong-group" ? 13 : item.Group }
        }).ToList();
        if (single == "duplicate-row")
        {
            results.Add(results[0]);
        }

        return Results.Json(new
        {
            codesResponse = new[]
            {
                new
                {
                    code = 0,
                    reqId = Guid.NewGuid(),
                    reqTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    isCheckedOffline = single == "offline",
                    codes = results
                }
            }
        });
    }

    private sealed record EmulatorRequest(EmulatorCode[] Codes,
        [property: JsonPropertyName("client_info")] EmulatorClient ClientInfo);

    private sealed record EmulatorCode(string Cis, int Pg);
    private sealed record EmulatorClient(string Name, string Version, string Id, string Token);
}

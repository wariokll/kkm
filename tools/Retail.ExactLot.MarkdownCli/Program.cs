using System.Globalization;
using System.Text.Json;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.ExactLot.Fixture.V1;

// Standalone synthetic administrator. Never launched by, or supplied to, the register process.
if (args is not (["--fixture", "targets"] or ["--fixture", "apply", _, _, _, _, _, _] or ["--fixture", "cancel", _, _, _, _]))
{
    Console.Error.WriteLine("Usage: --fixture targets");
    Console.Error.WriteLine("   or: --fixture apply <operation-uuid> <lot-id> <kopecks-per-unit> <expected-price-uuid> <expected-vat-uuid> <reason>");
    Console.Error.WriteLine("   or: --fixture cancel <operation-uuid> <lot-id> <markdown-uuid> <reason>");
    return 2;
}

static string Env(string key) => Environment.GetEnvironmentVariable("RETAIL_EXACT_LOT_ADMIN_" + key) ?? "";
static string Id(string value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty
    ? id.ToString() : throw new FormatException("The synthetic scope and request ids must be full nonempty UUIDs.");
static string Day(string value, bool optional = false)
{
    if (optional && value.Length == 0) return "";
    if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        throw new FormatException("The synthetic host returned an invalid date.");
    return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
static string OptionalId(string value) => value.Length == 0 ? "" : Id(value);
static long Positive(string value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var amount) && amount > 0
    ? amount : throw new FormatException("Lot id and price must be positive whole integers (kopecks per unit).");

try
{
    if (!Uri.TryCreate(Env("ENDPOINT"), UriKind.Absolute, out var endpoint) || endpoint.Scheme != "http"
        || endpoint.Host != "127.0.0.1" || endpoint.Port < 1024 || endpoint.AbsolutePath != "/" || endpoint.Query.Length != 0
        || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0)
        throw new FormatException("An explicit synthetic HTTP endpoint on 127.0.0.1 is required.");
    var token = Env("TOKEN");
    if (token.Length != 64 || !token.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
        throw new FormatException("A separate short-lived synthetic admin token is required.");
    var warehouse = Id(Env("WAREHOUSE"));
    var register = Id(Env("REGISTER"));
    var cashier = Id(Env("CASHIER"));
    var product = Id(Env("PRODUCT"));
    var priceType = Id(Env("PRICE_TYPE"));
    using var channel = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions
    {
        HttpHandler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }, DisposeHttpClient = true
    });
    var api = new ExactLot.ExactLotClient(channel);
    var auth = new Metadata { { "authorization", "Bearer " + token } };
    CallOptions Call() => new(auth, DateTime.UtcNow.AddSeconds(12));
    var cap = await api.MarkdownCapabilityAsync(new(), Call());
    if (!cap.SyntheticOnly || cap.Version != "exact-lot-fixture-v1" || cap.WarehouseId != warehouse || cap.RegisterId != register
        || cap.CashierId != cashier || cap.ProductId != product || cap.PriceTypeId != priceType)
        throw new FormatException("The host did not confirm the requested synthetic admin scope. No write request was sent.");
    if (args[1] == "targets")
    {
        var lots = await api.ListMarkdownTargetsAsync(new PreviewLotsRequest
        {
            WarehouseId = warehouse, RegisterId = register, ProductId = product
        }, Call());
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            synthetic = true, warehouse_local_date = Day(lots.WarehouseLocalDate),
            lots = lots.Lots.Select(item => new
            {
                lot_id = item.LotId, expiration_date = Day(item.ExpirationDate, optional: true), expired = item.Expired, free_quantity_milli = item.FreeQuantityMilli,
                standard_unit_amount_kopecks = item.HasStandardUnitAmountKopecks ? (long?)item.StandardUnitAmountKopecks : null,
                markdown_unit_amount_kopecks = item.HasMarkdownUnitAmountKopecks ? (long?)item.MarkdownUnitAmountKopecks : null,
                standard_price_id = OptionalId(item.StandardPriceId), standard_vat_rate_id = OptionalId(item.StandardVatRateId),
                markdown_id = OptionalId(item.MarkdownId)
            })
        }));
        return 0;
    }

    var operationId = Id(args[2]);
    var lot = Positive(args[3]);
    var apply = args[1] == "apply";
    var price = apply ? Positive(args[4]) : 0;
    var markdown = apply ? "" : Id(args[4]);
    var expectedPrice = apply ? Id(args[5]) : "";
    var expectedVat = apply ? Id(args[6]) : "";
    var reason = args[^1].Trim();
    if (reason.Length is < 1 or > 200)
        throw new FormatException("Enter a reason between 1 and 200 characters.");
    var result = apply ? await api.ApplyLotMarkdownAsync(new LotMarkdownRequest
    {
        OperationId = operationId, WarehouseId = warehouse, ProductId = product, PriceTypeId = priceType, LotId = lot,
        UnitAmountKopecks = price, Reason = reason, ExpectedStandardPriceId = expectedPrice, ExpectedVatRateId = expectedVat
    }, Call()) : await api.CancelLotMarkdownAsync(new CancelLotMarkdownRequest
    {
        OperationId = operationId, WarehouseId = warehouse, ProductId = product, PriceTypeId = priceType, LotId = lot,
        MarkdownId = markdown, Reason = reason
    }, Call());
    if (result.OperationId != operationId || !Guid.TryParseExact(result.MarkdownId, "D", out var resultId) || resultId == Guid.Empty
        || (apply ? result.Cancelled || result.MarkdownUnitAmountKopecks != price : !result.Cancelled || result.MarkdownId != markdown))
    {
        Console.Error.WriteLine("The reply does not match the request. Check the fixture; retry only the same operation UUID.");
        return 1;
    }
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        synthetic = true, operation_id = operationId, markdown_id = resultId.ToString(), lot_id = lot, cancelled = result.Cancelled,
        standard_unit_amount_kopecks = result.StandardUnitAmountKopecks, markdown_unit_amount_kopecks = result.MarkdownUnitAmountKopecks
    }));
    return 0;
}
catch (FormatException error)
{
    Console.Error.WriteLine(error.Message); // Only messages generated by local validation above.
    return 2;
}
catch (RpcException error)
{
    Console.Error.WriteLine($"Synthetic fixture: {error.StatusCode}. Retry only with the same operation UUID and unchanged fields.");
    return 1;
}
catch (Exception error) when (error is IOException or OperationCanceledException or HttpRequestException)
{
    Console.Error.WriteLine("No confirmation from the synthetic fixture. Retry only with the same operation UUID and unchanged fields.");
    return 1;
}

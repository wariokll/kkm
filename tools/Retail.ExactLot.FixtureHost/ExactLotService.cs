using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Npgsql;
using Retail.ExactLot.Fixture.V1;
using Retail.Audit;
using Retail.Inventory;
using Retail.Inventory.V1;
using Retail.Pricing;
using static Retail.Inventory.PostgresInventory;

internal sealed partial class ExactLotService(PostgresInventory inventory, FixtureSettings settings, NpgsqlDataSource dataSource, PostgresAuditJournal audit) : ExactLot.ExactLotBase
{
    private static readonly string Warehouse = FixtureData.Warehouse.ToString();
    private static readonly string Register = FixtureData.Register.ToString();
    private static readonly string Cashier = FixtureData.Cashier.ToString();

    public override Task<CapabilityReply> Capability(CapabilityRequest request, ServerCallContext call)
    {
        Authenticate(call);
        return Task.FromResult(BuildCapability());
    }

    private CapabilityReply BuildCapability() => new()
    {
        Version = "exact-lot-fixture-v1", SyntheticOnly = true, WarehouseId = Warehouse,
        RegisterId = Register, CashierId = Cashier, PriceTypeId = FixtureData.PriceType.ToString(),
        ProductId = FixtureData.Product.ToString(), ProductName = FixtureData.ProductName,
        WarehouseLocalDate = PreviewDate(settings.Today), QuantityDecimals = FixtureData.QuantityDecimals
    };

    public override Task<SaleQuote> Prepare(PrepareRequest request, ServerCallContext call)
    {
        Authenticate(call);
        var receipt = Id(request.ReceiptId);
        if (Id(request.WarehouseId) != FixtureData.Warehouse || Id(request.RegisterId) != FixtureData.Register)
            throw Fail(StatusCode.PermissionDenied, "The terminal and warehouse were not enrolled together.");
        if (request.Lines.Count is < 1 or > 32)
            throw Fail(StatusCode.InvalidArgument, "One to 32 explicit ordinary lines are required.");
        var basket = new PrepareRequest { ReceiptId = receipt.ToString(), WarehouseId = Warehouse, RegisterId = Register };
        var products = new HashSet<Guid>();

        foreach (var line in request.Lines.OrderBy(line => Id(line.ProductId)))
        {
            var product = Id(line.ProductId);
            if (!products.Add(product) || line.LotId < 1 || line.QuantityMilli is < 1 or > 1_000_000_000)
                throw Fail(StatusCode.InvalidArgument, "Exactly one explicit lot and a positive quantity per SKU are required.");
            basket.Lines.Add(new SelectedLot { ProductId = product.ToString(), LotId = line.LotId, QuantityMilli = line.QuantityMilli });
        }
        var canonical = basket.ToByteArray();
        var token = call.CancellationToken;
        return inventory.WriteAsync(async transaction =>
        {
            if (await ReadAsync(transaction, receipt, token) is { } saved)
            {
                if (!saved.Basket.AsSpan().SequenceEqual(canonical))
                    throw Fail(StatusCode.AlreadyExists, "The receipt ID already binds a different basket.");
                return saved.Quote;
            }

            await using var used = Command(transaction, "SELECT 1 FROM inventory_document WHERE id = $1;", receipt);
            if (await used.ExecuteScalarAsync(token) is not null)
                throw Fail(StatusCode.AlreadyExists, "The receipt ID already belongs to a stock document.");

            var date = settings.Today;
            await RequireAvailableAsync(transaction, basket.Lines, date, token);
            var quote = new SaleQuote
            {
                ReceiptId = basket.ReceiptId, State = SaleState.Prepared, CashierId = Cashier, RegisterId = Register,
                WarehouseId = Warehouse, Claim = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(32)),
                WarehouseLocalDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            };
            foreach (var line in basket.Lines)
            {
                var price = await QuoteCurrentAsync(transaction, line, date, token);
                quote.Lines.Add(price);
                quote.TotalKopecks = checked(quote.TotalKopecks + price.TotalKopecks);
            }

            await using var insert = Command(transaction, """
                INSERT INTO exact_fixture_sale
                    (receipt_id, register_id, cashier_id, warehouse_id, price_type_id, canonical_basket, quote, state)
                VALUES ($1,$2,$3,$4,$5,$6,$7,$8);
                """, receipt, FixtureData.Register, FixtureData.Cashier, FixtureData.Warehouse, FixtureData.PriceType,
                canonical, quote.ToByteArray(), (int)quote.State);
            await insert.ExecuteNonQueryAsync(token);
            foreach (var line in basket.Lines)
            {
                await using var hold = Command(transaction, """
                    INSERT INTO exact_fixture_hold (receipt_id, lot_id, qty) VALUES ($1,$2,$3);
                    """, receipt, line.LotId, line.QuantityMilli);
                await hold.ExecuteNonQueryAsync(token);
            }
            return quote;
        }, token);
    }

    public override Task<SaleQuote> Begin(ClaimRequest request, ServerCallContext call) =>
        TransitionAsync(request, SaleState.Begun, call);

    public override Task<SaleQuote> CancelBeforeBegin(ClaimRequest request, ServerCallContext call) =>
        TransitionAsync(request, SaleState.Cancelled, call);

    public override Task<SaleQuote> CommitEmulated(ClaimRequest request, ServerCallContext call) =>
        TransitionAsync(request, SaleState.CommittedEmulated, call);

    private Task<SaleQuote> TransitionAsync(ClaimRequest request, SaleState target, ServerCallContext call)
    {
        Authenticate(call);
        var receipt = Id(request.ReceiptId);
        var token = call.CancellationToken;
        return inventory.WriteAsync(async transaction =>
        {
            var saved = await ReadAsync(transaction, receipt, token) ??
                throw Fail(StatusCode.NotFound, "Unknown fixture receipt.");
            var quote = saved.Quote;
            if (!CryptographicOperations.FixedTimeEquals(request.Claim.Span, quote.Claim.Span))
                throw Fail(StatusCode.PermissionDenied, "The receipt claim does not match.");
            if (quote.State == target)
                return quote;

            switch (target)
            {
                case SaleState.Begun when quote.State == SaleState.Prepared:
                    // The lock and this same transaction cover clock, exact lots and price/VAT.
                    // A change before Begin is never silently repriced. Requote under a new receipt ID.
                    var date = settings.Today;
                    var begunLines = quote.Lines.Select(line => line.Selection).ToArray();
                    await RequireAvailableAsync(transaction, begunLines, date, token, receipt);
                    foreach (var line in quote.Lines)
                    {
                        if (!line.Equals(await QuoteCurrentAsync(transaction, line.Selection, date, token)))
                            throw Fail(StatusCode.FailedPrecondition, "Price or VAT changed; cancel and prepare a new receipt.");
                    }
                    break;
                case SaleState.Cancelled when quote.State == SaleState.Prepared:
                    break;
                case SaleState.CommittedEmulated when quote.State == SaleState.Begun:
                    // No price/date read after Begin, even following restart. No payment/fiscal fallback.
                    // Still verify physical stock and all holds on those exact lots before posting.
                    await RequireAvailableAsync(transaction, quote.Lines.Select(line => line.Selection).ToArray(),
                        null, token, receipt);
                    var sale = new PostSaleRequest { DocumentId = quote.ReceiptId, WarehouseId = quote.WarehouseId };
                    foreach (var item in quote.Lines)
                    {
                        sale.Lines.Add(new SaleLine { ProductId = item.Selection.ProductId, QuantityMilli = item.Selection.QuantityMilli });
                    }
                    var result = await inventory.PostInTransactionAsync(transaction, FixtureData.Cashier, receipt,
                        "sale", sale.ToByteArray(), null, null, async posting =>
                        {
                            foreach (var item in quote.Lines)
                            {
                                await AddMovementAsync(posting, receipt, item.Selection.LotId, -item.Selection.QuantityMilli, token);
                            }
                        }, token);
                    if (result.Duplicate)
                        throw Fail(StatusCode.FailedPrecondition, "Unexpected stock document outside the fixture lifecycle.");
                    break;
                default:
                    throw Fail(StatusCode.FailedPrecondition, "The receipt is not in the required state.");
            }

            if (target is SaleState.Cancelled or SaleState.CommittedEmulated)
            {
                // Commit/cancel must clear exactly the recorded per-lot holds or roll back.
                foreach (var line in quote.Lines)
                {
                    await using var release = Command(transaction, """
                        DELETE FROM exact_fixture_hold WHERE receipt_id = $1 AND lot_id = $2 AND qty = $3;
                        """, receipt, line.Selection.LotId, line.Selection.QuantityMilli);
                    if (await release.ExecuteNonQueryAsync(token) != 1)
                        throw Fail(StatusCode.FailedPrecondition, "The exact hold was not intact.");
                }
            }

            quote.State = target;
            await using var save = Command(transaction,
                "UPDATE exact_fixture_sale SET state = $2, quote = $3 WHERE receipt_id = $1;",
                receipt, (int)quote.State, quote.ToByteArray());
            if (await save.ExecuteNonQueryAsync(token) != 1)
                throw Fail(StatusCode.FailedPrecondition, "The fixture state was not updated.");
            return quote;
        }, token);
    }

    private static async Task RequireAvailableAsync(NpgsqlTransaction transaction, IReadOnlyList<SelectedLot> selection,
        DateOnly? date, CancellationToken token, Guid? ownReceipt = null)
    {
        var requested = new List<MovementLine>();
        foreach (var line in selection)
        {
            var product = Id(line.ProductId);
            await using var lot = Command(transaction, $"""
                SELECT l.expiration_date, COALESCE((
                    SELECT sum(qty) FROM exact_fixture_hold
                    WHERE lot_id = l.id AND receipt_id <> $4), 0)::bigint,
                    COALESCE((SELECT qty FROM exact_fixture_hold WHERE lot_id = l.id AND receipt_id = $4), 0)
                FROM inventory_lot AS l JOIN inventory_product AS p ON p.id = l.product_id
                WHERE l.id = $1 AND l.warehouse_id = $2 AND l.product_id = $3
                    AND {OrdinaryFixtureLotSql};
                """, line.LotId, FixtureData.Warehouse, product, ownReceipt ?? Guid.Empty);
            await using var row = await lot.ExecuteReaderAsync(token);
            if (!await row.ReadAsync(token))
                throw Fail(StatusCode.FailedPrecondition, "Selected lot is not an ordinary fixture lot for this product and warehouse.");
            if (date is { } today && !row.IsDBNull(0) && row.GetFieldValue<DateOnly>(0) < today)
                throw Fail(StatusCode.FailedPrecondition, "Selected lot has expired on the local warehouse date.");
            if (ownReceipt.HasValue && row.GetInt64(2) != line.QuantityMilli)
                throw Fail(StatusCode.FailedPrecondition, "The exact hold was not intact.");
            requested.Add(new MovementLine(new SaleLineData(product, checked(line.QuantityMilli + row.GetInt64(1))), line.LotId));
        }
        await AllocateStockAsync(transaction, FixtureData.Warehouse, requested.ToArray(), token);
    }

    private static async Task<QuotedLot> QuoteCurrentAsync(NpgsqlTransaction transaction, SelectedLot line,
        DateOnly date, CancellationToken token)
    {
        var price = await ReadStandardPriceAsync(transaction, Id(line.ProductId), date, token)
            ?? throw Fail(StatusCode.FailedPrecondition, "No supported effective ordinary price and VAT rate.");
        var markdown = await ReadActiveMarkdownAsync(transaction, line.LotId, Id(line.ProductId), date, price, token);
        var amount = markdown?.Amount ?? price.Amount;
        var (total, vat, _) = RegisterLinePricing.Calculate(amount, line.QuantityMilli, price.IncludesVat, price.Rate, 0);
        if (total <= 0)
            throw Fail(StatusCode.FailedPrecondition, "The fixture sale line rounds to a zero payable amount.");
        var quoted = new QuotedLot
        {
            Selection = line.Clone(), PriceId = price.Id.ToString(), UnitAmountKopecks = amount,
            VatCode = price.VatCode, PriceIncludesVat = price.IncludesVat, VatRateId = price.VatRateId.ToString(),
            VatRateBasisPoints = price.Rate, TotalKopecks = (long)total, VatKopecks = (long)vat
        };
        if (markdown is not null)
        {
            quoted.MarkdownId = markdown.Id.ToString();
            quoted.StandardUnitAmountKopecks = price.Amount;
        }
        return quoted;
    }

    private static async Task<(byte[] Basket, SaleQuote Quote)?> ReadAsync(NpgsqlTransaction transaction,
        Guid receipt, CancellationToken token)
    {
        await using var find = Command(transaction, """
            SELECT canonical_basket, quote, state FROM exact_fixture_sale
            WHERE receipt_id = $1 AND warehouse_id = $2 AND register_id = $3 AND cashier_id = $4 AND price_type_id = $5;
            """, receipt, FixtureData.Warehouse, FixtureData.Register, FixtureData.Cashier, FixtureData.PriceType);
        await using var row = await find.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token)) return null;
        var quote = SaleQuote.Parser.ParseFrom(row.GetFieldValue<byte[]>(1));
        if (quote.State != (SaleState)row.GetInt32(2) || quote.ReceiptId != receipt.ToString() ||
            quote.CashierId != Cashier || quote.RegisterId != Register || quote.WarehouseId != Warehouse)
            throw Fail(StatusCode.FailedPrecondition, "Fixture evidence is inconsistent.");
        return (row.GetFieldValue<byte[]>(0), quote);
    }

    private void Authenticate(ServerCallContext call)
    {
        var value = call.RequestHeaders.GetValue("authorization") ?? "";
        if (!value.StartsWith("Bearer ", StringComparison.Ordinal) || !CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.ASCII.GetBytes(value[7..])), settings.TokenHash))
            throw Fail(StatusCode.Unauthenticated, "The synthetic terminal credential was not accepted.");
    }

    private static Guid Id(string text) => Guid.TryParseExact(text, "D", out var value) && value != Guid.Empty
        ? value : throw Fail(StatusCode.InvalidArgument, "A nonempty canonical UUID is required.");

    private static RpcException Fail(StatusCode code, string detail) => new(new Status(code, detail));
}

using Google.Protobuf;
using Grpc.Core;
using Npgsql;
using Retail.ExactLot.Fixture.V1;
using static Retail.Inventory.PostgresInventory;

internal sealed partial class ExactLotService
{
    public override Task<CapabilityReply> MarkdownCapability(CapabilityRequest request, ServerCallContext call)
    {
        AuthenticateMarkdownAdmin(call);
        return Task.FromResult(BuildCapability());
    }

    public override Task<PreviewLotsReply> ListMarkdownTargets(PreviewLotsRequest request, ServerCallContext call)
    {
        AuthenticateMarkdownAdmin(call);
        RequirePreviewScope(request.WarehouseId, request.RegisterId, request.ProductId);
        return ReadPreviewLotsAsync(null, call.CancellationToken);
    }

    public override Task<LotMarkdownResult> ApplyLotMarkdown(LotMarkdownRequest request, ServerCallContext call)
    {
        AuthenticateMarkdownAdmin(call);
        RequireMarkdownScope(request.WarehouseId, request.ProductId, request.PriceTypeId);
        RequireReason(request.Reason);
        var operation = Id(request.OperationId);
        var expectedPrice = Id(request.ExpectedStandardPriceId);
        var expectedVat = Id(request.ExpectedVatRateId);
        if (request.LotId < 1 || request.UnitAmountKopecks <= 0)
            throw Fail(StatusCode.InvalidArgument, "Specify an exact lot and a positive markdown price.");
        return ApplyOrCancelAsync(operation, "apply", request.ToByteArray(), call, async (transaction, token) =>
        {
            var date = settings.Today;
            await RequireMarkdownLotAsync(transaction, request.LotId, date, token);
            var current = await ReadStandardPriceAsync(transaction, FixtureData.Product, date, token)
                ?? throw Fail(StatusCode.FailedPrecondition, "No supported effective ordinary price and VAT rate.");
            if (current.Id != expectedPrice || current.VatRateId != expectedVat)
                throw Fail(StatusCode.FailedPrecondition, "The standard price or VAT changed; refresh the markdown preview.");
            if (request.UnitAmountKopecks >= current.Amount)
                throw Fail(StatusCode.FailedPrecondition, "The manual price must be strictly lower than the current standard price.");
            await using var insert = Command(transaction, """
                INSERT INTO exact_fixture_lot_markdown
                    (id, lot_id, warehouse_id, product_id, price_type_id, standard_price_id, unit_amount_kopecks, effective_on)
                VALUES ($1,$2,$3,$4,$5,$6,$7,$8) ON CONFLICT DO NOTHING;
                """, operation, request.LotId, FixtureData.Warehouse, FixtureData.Product, FixtureData.PriceType,
                    current.Id, request.UnitAmountKopecks, date);
            if (await insert.ExecuteNonQueryAsync(token) != 1)
                throw Fail(StatusCode.FailedPrecondition, "Cancel this lot's previous markdown before applying another.");
            return new LotMarkdownResult
            {
                OperationId = operation.ToString(), MarkdownId = operation.ToString(),
                StandardUnitAmountKopecks = current.Amount, MarkdownUnitAmountKopecks = request.UnitAmountKopecks
            };
        });
    }

    public override Task<LotMarkdownResult> CancelLotMarkdown(CancelLotMarkdownRequest request, ServerCallContext call)
    {
        AuthenticateMarkdownAdmin(call);
        RequireMarkdownScope(request.WarehouseId, request.ProductId, request.PriceTypeId);
        RequireReason(request.Reason);
        var operation = Id(request.OperationId);
        var markdown = Id(request.MarkdownId);
        if (request.LotId < 1)
            throw Fail(StatusCode.InvalidArgument, "Specify an exact lot.");
        return ApplyOrCancelAsync(operation, "cancel", request.ToByteArray(), call, async (transaction, token) =>
        {
            // Cancellation is safe after the shelf expiry or a price change; it never allows a sale.
            await using var update = Command(transaction, """
                UPDATE exact_fixture_lot_markdown SET cancelled_by = $1
                WHERE id = $2 AND lot_id = $3 AND warehouse_id = $4 AND product_id = $5 AND price_type_id = $6
                    AND cancelled_by IS NULL
                RETURNING unit_amount_kopecks;
                """, operation, markdown, request.LotId, FixtureData.Warehouse, FixtureData.Product, FixtureData.PriceType);
            if (await update.ExecuteScalarAsync(token) is not long previous)
                throw Fail(StatusCode.FailedPrecondition, "The bound manual markdown is not active on this lot.");
            var current = await ReadStandardPriceAsync(transaction, FixtureData.Product, settings.Today, token);
            return new LotMarkdownResult
            {
                OperationId = operation.ToString(), MarkdownId = markdown.ToString(), Cancelled = true,
                StandardUnitAmountKopecks = current?.Amount ?? 0, MarkdownUnitAmountKopecks = previous
            };
        });
    }

    private Task<LotMarkdownResult> ApplyOrCancelAsync(Guid operation, string kind, byte[] request,
        ServerCallContext call, Func<NpgsqlTransaction, CancellationToken, Task<LotMarkdownResult>> transition)
    {
        var token = call.CancellationToken;
        return inventory.WriteAsync(async transaction =>
        {
            AuthenticateMarkdownAdmin(call); // A queued request must still be authorized once it has the lock.
            await using (var read = Command(transaction, """
                SELECT kind, request, reply FROM exact_fixture_markdown_operation WHERE id = $1;
                """, operation))
            await using (var row = await read.ExecuteReaderAsync(token))
            {
                if (await row.ReadAsync(token))
                {
                    if (row.GetString(0) != kind || !row.GetFieldValue<byte[]>(1).AsSpan().SequenceEqual(request))
                        throw Fail(StatusCode.AlreadyExists, "The markdown operation ID already binds different content.");
                    return LotMarkdownResult.Parser.ParseFrom(row.GetFieldValue<byte[]>(2));
                }
            }

            var reply = await transition(transaction, token);
            await using var save = Command(transaction, """
                INSERT INTO exact_fixture_markdown_operation (id, actor, kind, request, reply) VALUES ($1,$2,$3,$4,$5);
                """, operation, FixtureData.MarkdownAdministrator, kind, request, reply.ToByteArray());
            await save.ExecuteNonQueryAsync(token);
            await audit.AppendAsync(transaction, FixtureData.MarkdownAdministrator,
                kind == "apply" ? "fixture.lot_markdown_applied" : "fixture.lot_markdown_cancelled", operation, token);
            return reply;
        }, token);
    }

    private static async Task RequireMarkdownLotAsync(NpgsqlTransaction transaction, long lot, DateOnly date, CancellationToken token)
    {
        await using var lookup = Command(transaction, $"""
            SELECT l.expiration_date
            FROM inventory_lot AS l JOIN inventory_product AS p ON p.id = l.product_id
            WHERE l.id = $1 AND l.warehouse_id = $2 AND l.product_id = $3 AND {OrdinaryFixtureLotSql};
            """, lot, FixtureData.Warehouse, FixtureData.Product);
        await using var row = await lookup.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
            throw Fail(StatusCode.FailedPrecondition, "The lot is not an ordinary fixture lot in this warehouse.");
        if (!row.IsDBNull(0) && row.GetFieldValue<DateOnly>(0) < date)
            throw Fail(StatusCode.FailedPrecondition, "An expired fixture lot cannot be marked down.");
    }

    private void AuthenticateMarkdownAdmin(ServerCallContext call)
    {
        var header = call.RequestHeaders.GetValue("authorization") ?? "";
        if (!(settings.MarkdownAdmin?.Accepts(header) ?? false))
            throw Fail(StatusCode.PermissionDenied, "An active synthetic markdown administrator grant is required.");
    }

    private static void RequireMarkdownScope(string warehouse, string product, string priceType)
    {
        if (Id(warehouse) != FixtureData.Warehouse || Id(product) != FixtureData.Product ||
            Id(priceType) != FixtureData.PriceType)
            throw Fail(StatusCode.PermissionDenied, "The warehouse, SKU or price type is outside synthetic markdown scope.");
    }

    private static void RequireReason(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 240 || reason.Any(char.IsControl))
            throw Fail(StatusCode.InvalidArgument, "Provide a reason, up to 240 characters and without control characters.");
    }

    private sealed record StandardPrice(Guid Id, long Amount, string VatCode, bool IncludesVat, Guid VatRateId, int Rate);
    private sealed record ActiveMarkdown(Guid Id, long Amount);

    private static async Task<StandardPrice?> ReadStandardPriceAsync(NpgsqlTransaction transaction, Guid product,
        DateOnly date, CancellationToken token)
    {
        await using var command = Command(transaction, EffectiveProductPriceWithVatSql, product, FixtureData.PriceType, date);
        await using var row = await command.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token)) return null;
        var amount = row.GetInt64(5);
        // No composition with global discounts, and use the exact same VAT inclusion basis as the ordinary price.
        return amount is <= 0 or > 100_000_000_000 || row.GetInt32(9) != 0 || !row.GetBoolean(7)
            ? null : new StandardPrice(row.GetGuid(0), amount, row.GetString(6), true, row.GetGuid(10), row.GetInt32(16));
    }

    private static async Task<ActiveMarkdown?> ReadActiveMarkdownAsync(NpgsqlTransaction transaction, long lot,
        Guid product, DateOnly date, StandardPrice standard, CancellationToken token)
    {
        await using var lookup = Command(transaction, """
            SELECT id, unit_amount_kopecks FROM exact_fixture_lot_markdown
            WHERE lot_id = $1 AND warehouse_id = $2 AND product_id = $3 AND price_type_id = $4
                AND standard_price_id = $5 AND unit_amount_kopecks < $6 AND effective_on <= $7 AND cancelled_by IS NULL;
            """, lot, FixtureData.Warehouse, product, FixtureData.PriceType, standard.Id, standard.Amount, date);
        await using var row = await lookup.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? new ActiveMarkdown(row.GetGuid(0), row.GetInt64(1)) : null;
    }
}

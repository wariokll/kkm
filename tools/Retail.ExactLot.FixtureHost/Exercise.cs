using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.ExactLot.Fixture.V1;
using Retail.Access.V1;

internal static class Exercise
{
    private static readonly string First = "019b0000-0000-7000-8000-000000000101";
    private static readonly string NeverBegun = "019b0000-0000-7000-8000-000000000102";
    private static readonly string Third = "019b0000-0000-7000-8000-000000000103";
    private static readonly string RaceA = "019b0000-0000-7000-8000-000000000104";
    private static readonly string RaceB = "019b0000-0000-7000-8000-000000000105";
    private static readonly string Fresh = "019b0000-0000-7000-8000-000000000106";

    internal static async Task RunAsync(string mode, string address, string statePath)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != "http" || uri.Host != "127.0.0.1")
            throw new InvalidOperationException("Run the fixture exercise on 127.0.0.1 only.");
        using var channel = GrpcChannel.ForAddress(uri);
        var client = new ExactLot.ExactLotClient(channel);
        var headers = new Metadata { { "authorization", "Bearer " + FixtureSettings.ReadToken() } };
        DateTime Deadline() => DateTime.UtcNow.AddSeconds(12);
        if (mode == "check-unsupported")
        {
            var accounts = new Accounts.AccountsClient(channel);
            var session = await accounts.LoginAsync(new LoginRequest
            {
                Login = "fixture_admin", Password = Environment.GetEnvironmentVariable("EXACT_LOT_FIXTURE_OLD_ADMIN") ?? ""
            }, deadline: Deadline());
            var oldHeaders = new Metadata { { "authorization", "Bearer " + session.Token } };
            await ThrowsAsync(StatusCode.Unimplemented, () => client.CapabilityAsync(new(), oldHeaders, Deadline()).ResponseAsync);
            await ThrowsAsync(StatusCode.Unimplemented, () => client.PrepareAsync(new(), oldHeaders, Deadline()).ResponseAsync);
            await ThrowsAsync(StatusCode.Unimplemented, () => client.ListPreviewLotsAsync(new(), oldHeaders, Deadline()).ResponseAsync);
            await ThrowsAsync(StatusCode.Unimplemented, () => client.ResolvePreviewLotAsync(new(), oldHeaders, Deadline()).ResponseAsync);
            await ThrowsAsync(StatusCode.Unimplemented, () => client.MarkdownCapabilityAsync(new(), oldHeaders, Deadline()).ResponseAsync);
            await ThrowsAsync(StatusCode.Unimplemented, () => client.ApplyLotMarkdownAsync(new(), oldHeaders, Deadline()).ResponseAsync);
            await ThrowsAsync(StatusCode.Unimplemented, () => client.CancelLotMarkdownAsync(new(), oldHeaders, Deadline()).ResponseAsync);
            Console.WriteLine("Production server does not implement fixture previews, sales or markdowns; no fallback.");
            return;
        }
        if (mode == "check-no-legacy")
        {
            var bytes = Marshallers.Create<byte[]>(value => value, value => value);
            var caller = channel.CreateCallInvoker();
            var legacy = new Method<byte[], byte[]>(MethodType.Unary, "retail.inventory.v1.Stock", "SubmitRegisterSale", bytes, bytes);
            await ThrowsAsync(StatusCode.Unimplemented, () =>
                caller.AsyncUnaryCall(legacy, null, new CallOptions(headers, Deadline()), []).ResponseAsync);
            Console.WriteLine("Fixture server has no legacy SubmitRegisterSale.");
            return;
        }

        await ThrowsAsync(StatusCode.Unauthenticated, () => client.CapabilityAsync(new(), deadline: Deadline()).ResponseAsync);
        var capability = await client.CapabilityAsync(new(), headers, Deadline());
        Check(capability.SyntheticOnly && capability.Version == "exact-lot-fixture-v1");
        Check(capability.RegisterId == FixtureData.Register.ToString() && capability.CashierId == FixtureData.Cashier.ToString() &&
            capability.WarehouseId == FixtureData.Warehouse.ToString() && capability.PriceTypeId == FixtureData.PriceType.ToString());
        Check(capability.ProductId == FixtureData.Product.ToString() && capability.ProductName == FixtureData.ProductName &&
            capability.QuantityDecimals == FixtureData.QuantityDecimals);
        var adminHeaders = new Metadata { { "authorization", "Bearer " +
            (Environment.GetEnvironmentVariable("EXACT_LOT_FIXTURE_MARKDOWN_ADMIN_TOKEN") ?? "") } };
        var scope = new PreviewLotsRequest {
            WarehouseId = capability.WarehouseId, RegisterId = capability.RegisterId, ProductId = capability.ProductId
        };
        ResolvePreviewLotRequest Label(string code) => new() {
            WarehouseId = scope.WarehouseId, RegisterId = scope.RegisterId, ProductId = scope.ProductId, Code = code
        };
        Task<PreviewLotsReply> List() => client.ListPreviewLotsAsync(scope, headers, Deadline()).ResponseAsync;
        Task<PreviewLot> Resolve(string code) => client.ResolvePreviewLotAsync(Label(code), headers, Deadline()).ResponseAsync;
        PrepareRequest Basket(string id, long lot, long quantity)
        {
            var request = new PrepareRequest
            {
                ReceiptId = id, WarehouseId = capability.WarehouseId, RegisterId = capability.RegisterId
            };
            request.Lines.Add(new SelectedLot { ProductId = FixtureData.Product.ToString(), LotId = lot, QuantityMilli = quantity });
            return request;
        }
        Task<SaleQuote> Prepare(PrepareRequest request) => client.PrepareAsync(request, headers, Deadline()).ResponseAsync;
        Task<SaleQuote> Begin(SaleQuote q) => client.BeginAsync(Claim(q), headers, Deadline()).ResponseAsync;
        Task<SaleQuote> Cancel(SaleQuote q) => client.CancelBeforeBeginAsync(Claim(q), headers, Deadline()).ResponseAsync;
        Task<SaleQuote> Commit(SaleQuote q) => client.CommitEmulatedAsync(Claim(q), headers, Deadline()).ResponseAsync;
        Task<PreviewLotsReply> ListAdmin() => client.ListMarkdownTargetsAsync(scope, adminHeaders, Deadline()).ResponseAsync;
        Task<LotMarkdownResult> Apply(LotMarkdownRequest r) => client.ApplyLotMarkdownAsync(r, adminHeaders, Deadline()).ResponseAsync;
        Task<LotMarkdownResult> Remove(CancelLotMarkdownRequest r) => client.CancelLotMarkdownAsync(r, adminHeaders, Deadline()).ResponseAsync;
        LotMarkdownRequest Markdown(int op, PreviewLot lot, long amount) => new()
        {
            OperationId = Op(op), WarehouseId = scope.WarehouseId, ProductId = scope.ProductId,
            PriceTypeId = capability.PriceTypeId, LotId = lot.LotId, UnitAmountKopecks = amount,
            ExpectedStandardPriceId = lot.StandardPriceId, ExpectedVatRateId = lot.StandardVatRateId,
            Reason = "Учебная ручная уценка"
        };
        CancelLotMarkdownRequest RemoveRequest(int op, LotMarkdownRequest source) => new()
        {
            OperationId = Op(op), WarehouseId = source.WarehouseId, ProductId = source.ProductId,
            PriceTypeId = source.PriceTypeId, LotId = source.LotId, MarkdownId = source.OperationId,
            Reason = "Учебная отмена"
        };

        if (mode == "exercise-before")
        {
            await ThrowsAsync(StatusCode.Unauthenticated, () => client.ListPreviewLotsAsync(scope, deadline: Deadline()).ResponseAsync);
            await ThrowsAsync(StatusCode.Unauthenticated, () => client.ResolvePreviewLotAsync(Label("LOT1"), deadline: Deadline()).ResponseAsync);
            var unscoped = scope.Clone();
            unscoped.ProductId = First;
            await ThrowsAsync(StatusCode.PermissionDenied, () => client.ListPreviewLotsAsync(unscoped, headers, Deadline()).ResponseAsync);
            var unscopedLabel = Label("LOT1");
            unscopedLabel.RegisterId = First;
            await ThrowsAsync(StatusCode.PermissionDenied, () => client.ResolvePreviewLotAsync(unscopedLabel, headers, Deadline()).ResponseAsync);
            var listed = await List();
            Check(listed.WarehouseLocalDate == capability.WarehouseLocalDate && listed.Lots.Count == 2);
            var previewFirst = listed.Lots.Single(lot => lot.LotId == 1);
            Check(previewFirst.ExpirationDate == "2031-02-14" && !previewFirst.Expired &&
                previewFirst.FreeQuantityMilli == 8000 && previewFirst.WarehouseLocalDate == listed.WarehouseLocalDate &&
                (await Resolve(previewFirst.Code)).Equals(previewFirst));
            foreach (var bad in new[] { "LOT1", "2000000000015", previewFirst.Code + " ", previewFirst.Code[..^1] + "01" })
                await ThrowsAsync(StatusCode.InvalidArgument, () => Resolve(bad));
            await ThrowsAsync(StatusCode.NotFound, () => Resolve("LOT1:11111111111111111111111111111111:1"));
            File.WriteAllText(statePath + ".label", previewFirst.Code);
            Check((await client.MarkdownCapabilityAsync(new(), adminHeaders, Deadline())).Equals(capability));
            await ThrowsAsync(StatusCode.PermissionDenied, () => client.MarkdownCapabilityAsync(new(), headers, Deadline()).ResponseAsync);
            await ThrowsAsync(StatusCode.Unauthenticated, () => client.CapabilityAsync(new(), adminHeaders, Deadline()).ResponseAsync);
            Check((await ListAdmin()).Equals(listed));
            var lot1Markdown = Markdown(1, previewFirst, 850);
            await ThrowsAsync(StatusCode.PermissionDenied, () => client.ApplyLotMarkdownAsync(lot1Markdown, headers, Deadline()).ResponseAsync);
            var noReason = lot1Markdown.Clone();
            noReason.Reason = " ";
            await ThrowsAsync(StatusCode.InvalidArgument, () => Apply(noReason));
            var wrongWarehouse = lot1Markdown.Clone();
            wrongWarehouse.WarehouseId = Third;
            await ThrowsAsync(StatusCode.PermissionDenied, () => Apply(wrongWarehouse));
            var notLower = lot1Markdown.Clone();
            notLower.UnitAmountKopecks = 1200;
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Apply(notLower), "strictly lower");
            var nonpositive = lot1Markdown.Clone();
            nonpositive.UnitAmountKopecks = 0;
            await ThrowsAsync(StatusCode.InvalidArgument, () => Apply(nonpositive));
            var wrongVatVersion = lot1Markdown.Clone();
            wrongVatVersion.ExpectedVatRateId = FixtureData.VatAfter.ToString();
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Apply(wrongVatVersion), "price or VAT changed");
            var applied = await Apply(lot1Markdown);
            Check(!applied.Cancelled && applied.StandardUnitAmountKopecks == 1200 &&
                applied.MarkdownUnitAmountKopecks == 850 && (await Apply(lot1Markdown)).Equals(applied));
            var changed = lot1Markdown.Clone();
            changed.Reason = "Другая причина";
            await ThrowsAsync(StatusCode.AlreadyExists, () => Apply(changed));
            var replacement = Markdown(20, previewFirst, 700);
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Apply(replacement), "previous markdown");
            var discounted = await Resolve(previewFirst.Code);
            Check(discounted.MarkdownUnitAmountKopecks == 850 && discounted.MarkdownId == applied.MarkdownId &&
                discounted.StandardUnitAmountKopecks == 1200);
            var secondUnchanged = (await ListAdmin()).Lots.Single(lot => lot.LotId == 2);
            Check(!secondUnchanged.HasMarkdownUnitAmountKopecks && secondUnchanged.StandardUnitAmountKopecks == 1200);

            var wrongTerminal = Basket(First, 1, 1250);
            wrongTerminal.RegisterId = NeverBegun;
            await ThrowsAsync(StatusCode.PermissionDenied, () => Prepare(wrongTerminal));
            await ThrowsAsync(StatusCode.InvalidArgument, () => Prepare(Basket(First, 0, 1000)));
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Prepare(Basket(First, 2, 4000))); // FIFO lot has 8,000.
            var first = await Prepare(Basket(First, 1, 1250));
            Check(first.State == SaleState.Prepared && first.TotalKopecks == 1063 && first.Lines[0].VatKopecks == 177 &&
                first.Lines[0].PriceIncludesVat && first.Lines[0].MarkdownId == applied.MarkdownId &&
                first.Lines[0].StandardUnitAmountKopecks == 1200);
            Check(first.Lines[0].PriceId == FixtureData.PriceBefore.ToString() && first.Lines[0].VatRateId == FixtureData.VatBefore.ToString());
            Check(first.WarehouseLocalDate == "2031-02-14");
            Check((await Prepare(Basket(First, 1, 1250))).Equals(first));
            await ThrowsAsync(StatusCode.AlreadyExists, () => Prepare(Basket(First, 2, 1000)));
            await ThrowsAsync(StatusCode.PermissionDenied, () =>
                client.BeginAsync(new ClaimRequest { ReceiptId = First, Claim = ByteString.Empty }, headers, Deadline()).ResponseAsync);
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Commit(first));
            var begun = await Begin(first);
            Check(begun.State == SaleState.Begun && (await Begin(begun)).Equals(begun));
            Check((await Resolve(previewFirst.Code)).FreeQuantityMilli == 6750);
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Cancel(begun));
            File.WriteAllBytes(statePath + ".begun", begun.ToByteArray());

            var beforeCancel = await Prepare(Basket(Op(101), 1, 500));
            Check(beforeCancel.Lines[0].MarkdownId == applied.MarkdownId);
            var removingFirst = RemoveRequest(2, lot1Markdown);
            await ThrowsAsync(StatusCode.PermissionDenied, () =>
                client.CancelLotMarkdownAsync(removingFirst, headers, Deadline()).ResponseAsync);
            var wrongLot = removingFirst.Clone();
            wrongLot.LotId = 2;
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Remove(wrongLot), "not active");
            var removal = await Remove(removingFirst);
            Check(removal.Cancelled && (await Remove(removingFirst)).Equals(removal));
            Check((await Apply(lot1Markdown)).Equals(applied)); // A replay must not re-enable the discount.
            Check(!(await Resolve(previewFirst.Code)).HasMarkdownUnitAmountKopecks);
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Begin(beforeCancel), "Price or VAT changed");
            Check((await Cancel(beforeCancel)).State == SaleState.Cancelled);
            var newStandard = await Prepare(Basket(Op(102), 1, 500));
            Check(newStandard.TotalKopecks == 600 && newStandard.Lines[0].MarkdownId.Length == 0);
            await Cancel(newStandard);
            Check((await Begin(begun)).Equals(begun));
            File.WriteAllBytes(statePath + ".apply", lot1Markdown.ToByteArray());
            File.WriteAllBytes(statePath + ".applied", applied.ToByteArray());

            var almostFree = Markdown(3, secondUnchanged, 1);
            await Apply(almostFree);
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Prepare(Basket(Op(103), 2, 1)), "zero payable");
            await Remove(RemoveRequest(4, almostFree));

            var prepared = await Task.WhenAll(Race(RaceA), Race(RaceB));
            Check(prepared.Count(q => q is not null) == 1);
            var winner = prepared.Single(q => q is not null)!;
            Check(winner.Lines[0].Selection.LotId == 2 && winner.TotalKopecks == 3600);
            Check((await List()).Lots.Single(lot => lot.LotId == 2).FreeQuantityMilli == 0);
            var cancelled = await Cancel(winner);
            Check(cancelled.State == SaleState.Cancelled && (await Cancel(winner)).Equals(cancelled));
            Check((await List()).Lots.Single(lot => lot.LotId == 2).FreeQuantityMilli == 3000);
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Begin(winner));
            var waiting = await Prepare(Basket(NeverBegun, 2, 1000));
            File.WriteAllBytes(statePath + ".pending", waiting.ToByteArray());
            var oldBasis = Markdown(5, secondUnchanged, 1000);
            await Apply(oldBasis);
            File.WriteAllBytes(statePath + ".old-basis", oldBasis.ToByteArray());
            Console.WriteLine("Markdown before boundary: fractional gross 1063, VAT 177; cancelled markdown not resurrected by replay.");
            Console.WriteLine("Phase 1: scoped read-only lot preview with exact LOT1 match and held stock; concurrent reservations, immutable price/VAT, no FIFO fallback.");

            async Task<SaleQuote?> Race(string id)
            {
                try { return await Prepare(Basket(id, 2, 3000)); }
                catch (RpcException error) when (error.StatusCode == StatusCode.FailedPrecondition) { return null; }
            }
        }
        else
        {
            var begun = SaleQuote.Parser.ParseFrom(File.ReadAllBytes(statePath + ".begun"));
            var waiting = SaleQuote.Parser.ParseFrom(File.ReadAllBytes(statePath + ".pending"));
            var afterMidnight = await Resolve(File.ReadAllText(statePath + ".label"));
            Check(afterMidnight.WarehouseLocalDate == "2031-02-15" && afterMidnight.Expired &&
                afterMidnight.FreeQuantityMilli == 6750 && (await List()).Lots.First().Equals(afterMidnight));
            Check((await Prepare(Basket(First, 1, 1250))).Equals(begun)); // Persisted Prepare not reevaluated.
            Check((await Begin(begun)).Equals(begun));
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Cancel(begun));
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Prepare(Basket(Third, 1, 1000)), "has expired");
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Begin(waiting), "Price or VAT changed"); // Price/VAT changed before Begin.
            Check((await Cancel(waiting)).State == SaleState.Cancelled);
            var originalRequest = LotMarkdownRequest.Parser.ParseFrom(File.ReadAllBytes(statePath + ".apply"));
            var originalReply = LotMarkdownResult.Parser.ParseFrom(File.ReadAllBytes(statePath + ".applied"));
            Check((await Apply(originalRequest)).Equals(originalReply));
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Apply(Markdown(10, afterMidnight, 500)), "expired");
            var oldBasis = LotMarkdownRequest.Parser.ParseFrom(File.ReadAllBytes(statePath + ".old-basis"));
            var staleIntent = oldBasis.Clone();
            staleIntent.OperationId = Op(11);
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Apply(staleIntent), "price or VAT changed");
            var current = (await ListAdmin()).Lots.Single(lot => lot.LotId == 2);
            Check(current.StandardUnitAmountKopecks == 2200 && !current.HasMarkdownUnitAmountKopecks);
            await Remove(RemoveRequest(6, oldBasis));
            var refreshedMarkdown = Markdown(7, current, 1980);
            await Apply(refreshedMarkdown);
            var fresh = await Prepare(Basket(Fresh, 2, 3000));
            Check(fresh.WarehouseLocalDate == "2031-02-15" && fresh.TotalKopecks == 5940 && fresh.Lines[0].VatKopecks == 540 &&
                fresh.Lines[0].VatRateId == FixtureData.VatAfter.ToString() && fresh.Lines[0].MarkdownId == refreshedMarkdown.OperationId);
            Check((await Cancel(fresh)).State == SaleState.Cancelled);
            await Remove(RemoveRequest(8, refreshedMarkdown));
            Check(!(await Resolve(current.Code)).HasMarkdownUnitAmountKopecks);
            var committed = await Commit(begun);
            Check(committed.State == SaleState.CommittedEmulated && committed.TotalKopecks == begun.TotalKopecks &&
                committed.Lines[0].Equals(begun.Lines[0]) && committed.WarehouseLocalDate == begun.WarehouseLocalDate);
            Check((await Commit(begun)).Equals(committed) && committed.TotalKopecks == 1063 &&
                committed.Lines[0].VatKopecks == 177 && committed.Lines[0].MarkdownId == originalReply.MarkdownId);
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Cancel(committed));
            Console.WriteLine("Phase 2: restart + Moscow midnight; no repricing after Begin, exact emulated commit and byte-identical replay.");
        }
    }

    private static string Op(int n) =>
        FormattableString.Invariant($"019b0000-0000-7000-8000-00000001{n:D4}");

    private static ClaimRequest Claim(SaleQuote quote) => new() { Claim = quote.Claim, ReceiptId = quote.ReceiptId };

    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Exact-lot fixture invariant failed.");
    }

    private static async Task ThrowsAsync<T>(StatusCode expected, Func<Task<T>> rpc, string? detail = null)
    {
        try { await rpc(); }
        catch (RpcException error) when (error.StatusCode == expected &&
            (detail is null || error.Status.Detail.Contains(detail, StringComparison.Ordinal))) { return; }
        throw new InvalidOperationException($"Expected gRPC status {expected}.");
    }
}

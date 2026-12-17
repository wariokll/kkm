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
            Console.WriteLine("Production server does not implement the v1 fixture capability, prepare or previews; no fallback.");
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
            var wrongTerminal = Basket(First, 1, 1000);
            wrongTerminal.RegisterId = NeverBegun;
            await ThrowsAsync(StatusCode.PermissionDenied, () => Prepare(wrongTerminal));
            await ThrowsAsync(StatusCode.InvalidArgument, () => Prepare(Basket(First, 0, 1000)));
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Prepare(Basket(First, 2, 4000))); // FIFO lot has 8,000.
            var first = await Prepare(Basket(First, 1, 1000));
            Check(first.State == SaleState.Prepared && first.TotalKopecks == 1200 && first.Lines[0].VatKopecks == 200);
            Check(first.Lines[0].PriceId == FixtureData.PriceBefore.ToString() && first.Lines[0].VatRateId == FixtureData.VatBefore.ToString());
            Check(first.WarehouseLocalDate == "2031-02-14");
            Check((await Prepare(Basket(First, 1, 1000))).Equals(first));
            await ThrowsAsync(StatusCode.AlreadyExists, () => Prepare(Basket(First, 2, 1000)));
            await ThrowsAsync(StatusCode.PermissionDenied, () =>
                client.BeginAsync(new ClaimRequest { ReceiptId = First, Claim = ByteString.Empty }, headers, Deadline()).ResponseAsync);
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Commit(first));
            var begun = await Begin(first);
            Check(begun.State == SaleState.Begun && (await Begin(begun)).Equals(begun));
            Check((await Resolve(previewFirst.Code)).FreeQuantityMilli == 7000);
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Cancel(begun));
            File.WriteAllBytes(statePath + ".begun", begun.ToByteArray());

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
                afterMidnight.FreeQuantityMilli == 7000 && (await List()).Lots.First().Equals(afterMidnight));
            Check((await Prepare(Basket(First, 1, 1000))).Equals(begun)); // Persisted Prepare not reevaluated.
            Check((await Begin(begun)).Equals(begun));
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Cancel(begun));
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Prepare(Basket(Third, 1, 1000)), "has expired");
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Begin(waiting), "Price or VAT changed"); // Price/VAT changed before Begin.
            Check((await Cancel(waiting)).State == SaleState.Cancelled);
            var fresh = await Prepare(Basket(Fresh, 2, 3000));
            Check(fresh.WarehouseLocalDate == "2031-02-15" && fresh.TotalKopecks == 6600 &&
                fresh.Lines[0].VatRateId == FixtureData.VatAfter.ToString());
            Check((await Cancel(fresh)).State == SaleState.Cancelled);
            var committed = await Commit(begun);
            Check(committed.State == SaleState.CommittedEmulated && committed.TotalKopecks == begun.TotalKopecks &&
                committed.Lines[0].Equals(begun.Lines[0]) && committed.WarehouseLocalDate == begun.WarehouseLocalDate);
            Check((await Commit(begun)).Equals(committed));
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Cancel(committed));
            Console.WriteLine("Phase 2: restart + Moscow midnight; no repricing after Begin, exact emulated commit and byte-identical replay.");
        }
    }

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

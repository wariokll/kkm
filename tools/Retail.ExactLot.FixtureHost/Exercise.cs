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
            Console.WriteLine("Production server does not implement the v1 fixture capability or prepare; no fallback.");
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
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Cancel(begun));
            File.WriteAllBytes(statePath + ".begun", begun.ToByteArray());

            var prepared = await Task.WhenAll(Race(RaceA), Race(RaceB));
            Check(prepared.Count(q => q is not null) == 1);
            var winner = prepared.Single(q => q is not null)!;
            Check(winner.Lines[0].Selection.LotId == 2 && winner.TotalKopecks == 3600);
            var cancelled = await Cancel(winner);
            Check(cancelled.State == SaleState.Cancelled && (await Cancel(winner)).Equals(cancelled));
            await ThrowsAsync(StatusCode.FailedPrecondition, () => Begin(winner));
            var waiting = await Prepare(Basket(NeverBegun, 2, 1000));
            File.WriteAllBytes(statePath + ".pending", waiting.ToByteArray());
            Console.WriteLine("Phase 1: genuine concurrent exact hold, immutable price/VAT, wrong terminal and FIFO fallback refused.");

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

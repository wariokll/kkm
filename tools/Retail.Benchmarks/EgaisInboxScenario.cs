using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using System.Security.Cryptography;
using System.Xml.Linq;
using Retail.Access.V1;
using Retail.Egais.V1;
using Retail.Integrations.V1;
using Retail.Inventory.V1;
using Retail.Register;

internal static class EgaisInboxScenario
{
    private const string Date = "2030-01-01";
    private const string Connection = "fixture";

    public static async Task RunAsync(Uri address, int emulatorPort)
    {
        using var limit = ScenarioBudget.Start(90);
        var token = limit.Token;
        var fixture = new UtmEmulator();
        await using var application = fixture.CreateHost(emulatorPort);
        await application.StartAsync(token);
        using var channel = GrpcChannel.ForAddress(address);
        var admin = await BenchmarkAccess.AdminAsync(channel, address, token);
        var exchange = new IntegrationExchange.IntegrationExchangeClient(admin);
        var accounts = new Accounts.AccountsClient(admin);
        var clerk = await EmployeeAsync("stock_clerk");
        var otherClerk = await EmployeeAsync("stock_clerk");
        var cashierPassword = Guid.NewGuid().ToString("N");
        var cashier = await EmployeeAsync("cashier", cashierPassword);
        var inbox = new EgaisInbox.EgaisInboxClient(BenchmarkAccess.Authorized(channel, clerk));
        var others = new EgaisInbox.EgaisInboxClient(BenchmarkAccess.Authorized(channel, otherClerk));
        var cashierInbox = new EgaisInbox.EgaisInboxClient(BenchmarkAccess.Authorized(channel, cashier));
        await ExpectErrorAsync(Refresh(Page(0, 2)), StatusCode.FailedPrecondition);
        await exchange.PublishRuleAsync(new IntegrationRule
        {
            Id = NewId(), Adapter = "egais-utm", Operation = "receive-waybills", Enabled = true, EffectiveFrom = Date
        }, cancellationToken: token);

        var initial = Page(0, 2);
        await ExpectErrorAsync(cashierInbox.RefreshAsync(initial, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        await ExpectErrorAsync(cashierInbox.ListWaybillsAsync(new ListEgaisWaybillsRequest { Connection = Connection },
            cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        await ExpectErrorAsync(List("unknown", 0), StatusCode.NotFound);
        Require((await List(Connection, 0)).Waybills.Count == 0, "fresh inbox");

        var accepted = await Refresh(initial);
        var firstPage = await Complete(initial, expectedAttempts: 1);
        Require(!accepted.Duplicate && firstPage.Result is { Added: 2, HasMore: true, NextOffset: 2 }
            && firstPage.RequestedBy == clerk.User.Id, "first page includes a waybill and an early registration");
        Require((await Refresh(initial)).Refresh.Equals(firstPage), "exact repeat returns the original job result");
        await ExpectErrorAsync(others.GetRefreshAsync(new GetEgaisRefreshRequest { Id = initial.Id },
            cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
        var changed = initial.Clone();
        changed.Offset++;
        await ExpectErrorAsync(Refresh(changed), StatusCode.AlreadyExists);

        var partial = (await List(Connection, 0)).Waybills.Single();
        Require(partial.Number == "BILL-A" && partial.Status == EgaisWaybillStatus.AwaitingRegistration,
            "a loaded waybill waits for its registration");
        Require((await Get(partial.Id)).Lines.Select(line => line.Quantity).SequenceEqual(new[] { "6", "0.1250" }),
            "unpacked quantity retains decimal precision");

        var secondPage = await Run(Page(2, 2), 1);
        Require(secondPage.Result is { Added: 0, Invalid: 1, HasMore: true, NextOffset: 4 },
            "an invalid XML document is isolated from other document types");

        fixture.FailRegistrationOnce();
        var remainder = await Run(Page(4, 10), 2);
        Require(remainder.Result is { Added: 2, Unchanged: 0, Unavailable: 1, HasMore: false, NextOffset: 7 },
            "retry resumes after a transport failure and missing files are reported");
        var first = await Get(partial.Id);
        Require(first.Summary is { Status: EgaisWaybillStatus.PendingAcceptance, RegistrationId: "TTN-TEST-A" }
            && first.Lines.Select(line => line.RegisteredForm2).SequenceEqual(new[] { "FB-A1", "FB-A2" })
            && first.Lines[0].PreviousForm2 == "FB-SUPPLIER", "registration matches lines by identity, not order");

        var summaries = new List<EgaisWaybillSummary>();
        long cursor = 0;
        ListEgaisWaybillsReply page;
        do
        {
            page = await List(Connection, cursor);
            cursor = page.NextPosition;
            summaries.AddRange(page.Waybills);
        } while (page.HasMore);
        Require(summaries.Count == 3 && summaries.Count(bill => bill.Status == EgaisWaybillStatus.PendingAcceptance) == 2
            && summaries.Single(bill => bill.Status == EgaisWaybillStatus.NeedsReview).ReviewCode == "invalid-document"
            && summaries.Single(bill => bill.Number == "BILL-B").RegistrationId == "TTN-TEST-B", "ordered inbox and out-of-order registration");
        var empty = await List(Connection, cursor);
        Require(empty.Waybills.Count == 0 && !empty.HasMore && empty.NextPosition == cursor, "empty page at the current cursor");
        await ExpectErrorAsync(Get(NewId()), StatusCode.NotFound);
        var sameDocuments = await Run(Page(0, 10), 1);
        Require(sameDocuments.Result is { Added: 0, Unchanged: 5, Unavailable: 1 }, "document copies are deduplicated across separate refreshes");

        fixture.ChangeFirstWaybill();
        var conflict = await Run(Page(0, 10), 1);
        Require(conflict.Result is { Added: 0, Conflicts: 1 }, "changed bytes under the same transport identity");
        var preserved = await Get(partial.Id);
        Require(preserved.Summary.Status == EgaisWaybillStatus.NeedsReview && preserved.Summary.ReviewCode == "transport-content-conflict"
            && preserved.Lines[0].Quantity == first.Lines[0].Quantity, "a conflict preserves the original and prevents acceptance");

        fixture.AddAmbiguousRegistration();
        await Run(Page(7, 10), 1);
        var ambiguous = await Get(summaries.Single(bill => bill.Number == "BILL-B").Id);
        Require(ambiguous.Summary.Status == EgaisWaybillStatus.NeedsReview
            && ambiguous.Summary.ReviewCode == "registration-match-ambiguous" && ambiguous.Summary.RegistrationId.Length == 0,
            "two matching registrations require review without selecting one arbitrarily");
        Console.WriteLine("EGAIS inbox passed: roles, paging, registration ordering, fractional quantities, retry, deduplication and conflict.");
        await VerifyActsAsync();

        async Task<ReconcileEgaisChequeRequest> RetainedReviewAsync(EgaisChequeReviewKind kind, Guid receipt)
        {
            var reviewer = new Stock.StockClient(admin);
            EgaisChequeReview? listed = null;
            var offset = 0;
            while (true)
            {
                var page = await reviewer.ListPendingEgaisChequeReviewsAsync(new ListPendingEgaisChequeReviewsRequest
                {
                    Offset = offset, PageSize = 2
                }, cancellationToken: token);
                listed = page.Items.SingleOrDefault(item => item.Key.Kind == kind && item.ReceiptId == receipt.ToString());
                if (listed is not null || !page.HasMore)
                {
                    break;
                }
                offset = page.NextOffset;
            }
            Require(listed is { Status: EgaisSaleChequeStatus.Unknown, DocumentXml.Length: 0, ParticipantId: "030000100001",
                DocumentNumber: > 0, FiscalShiftNumber: > 0, RegisterId.Length: > 0 }, "list an uncertain operation and its fiscal coordinates");
            var review = await reviewer.GetEgaisChequeReviewAsync(listed!.Key, cancellationToken: token);
            XNamespace cheque = "http://fsrar.ru/WEGAIS/ChequeV3";
            var xml = XElement.Parse(review.DocumentXml.ToStringUtf8());
            var identity = Guid.Parse(xml.Descendants(cheque + "Identity").Single().Value);
            var retained = fixture.RetainedChequeFor(identity);
            Require(review.DocumentXml.Span.SequenceEqual(retained.Request), "the review exports the exact original XML from the submitted operation");
            return new ReconcileEgaisChequeRequest
            {
                Key = review.Key, DocumentXml = ByteString.CopyFrom(retained.Request), ReplyXml = ByteString.CopyFrom(retained.Response),
                EvidenceNote = "UTM fixture retained the paired request and reply from the same transaction."
            };
        }

        async Task<Session> EmployeeAsync(string role, string? password = null)
        {
            var login = $"egais-{Guid.NewGuid():N}"[..25];
            password ??= Guid.NewGuid().ToString("N");
            await accounts.CreateUserAsync(new CreateUserRequest { Login = login, Password = password, Roles = { role } },
                cancellationToken: token);
            return await BenchmarkAccess.LoginAsync(channel, address, login, password, token);
        }

        Task<RefreshEgaisInboxReply> Refresh(RefreshEgaisInboxRequest request) =>
            inbox.RefreshAsync(request, cancellationToken: token).ResponseAsync;

        Task<ListEgaisWaybillsReply> List(string connection, long after) =>
            inbox.ListWaybillsAsync(new ListEgaisWaybillsRequest { Connection = connection, AfterPosition = after, PageSize = 1 },
                cancellationToken: token).ResponseAsync;

        Task<EgaisWaybill> Get(string id) =>
            inbox.GetWaybillAsync(new GetEgaisWaybillRequest { Connection = Connection, Id = id }, cancellationToken: token).ResponseAsync;

        async Task VerifyActsAsync()
        {
            const int receiptOffset = 18;
            fixture.EnableActs();
            var imported = await Run(Page(8, 10), 1);
            Require(imported.Result.Added == 10, "five new waybills are ready for decisions");
            var bills = await inbox.ListWaybillsAsync(new ListEgaisWaybillsRequest { Connection = Connection }, cancellationToken: token);
            var accept = Decision("C", EgaisActDecision.Accept);
            var refuse = Decision("D", EgaisActDecision.Refuse);
            var differences = Decision("E", EgaisActDecision.Differences);
            var rejected = Decision("F", EgaisActDecision.Accept);
            var supplierRefused = Decision("G", EgaisActDecision.Differences);
            supplierRefused.Differences.Add(new EgaisDifference { Identity = "1", ActualQuantity = "0" });
            var line = new EgaisDifference { Identity = "1", ActualQuantity = "1.00", RefusedMarks = { "FIXTURE-MARK-2" } };
            differences.Differences.Add(line);
            differences.Differences.Add(new EgaisDifference { Identity = "2", ActualQuantity = "0.0750" });
            await ExpectErrorAsync(Submit(accept), StatusCode.FailedPrecondition);
            await exchange.PublishRuleAsync(new IntegrationRule
            {
                Id = NewId(), Adapter = "egais-utm", Operation = "send-waybill-act", Enabled = true, EffectiveFrom = Date
            }, cancellationToken: token);
            await ExpectErrorAsync(cashierInbox.SubmitActAsync(accept, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
            var conflictRequest = accept.Clone();
            conflictRequest.WaybillId = partial.Id;
            await ExpectErrorAsync(Submit(conflictRequest), StatusCode.FailedPrecondition);
            var invalid = differences.Clone();
            invalid.Differences[0].RefusedMarks[0] = "OTHER-WAYBILL-MARK";
            await ExpectErrorAsync(Submit(invalid), StatusCode.InvalidArgument);
            invalid = differences.Clone();
            invalid.Differences[0].ActualQuantity = "2.5";
            await ExpectErrorAsync(Submit(invalid), StatusCode.InvalidArgument);

            var replies = await Task.WhenAll(Submit(accept), Submit(accept));
            Require(replies.Count(reply => !reply.Duplicate) == 1, "concurrent decisions enqueue a single act");
            await Task.WhenAll(Submit(refuse), Submit(differences), Submit(rejected), Submit(supplierRefused));
            var submittedAccept = await WaitForAct(accept.Id, EgaisActStatus.AwaitingTicket);
            await WaitForAct(refuse.Id, EgaisActStatus.AwaitingTicket);
            var unknown = await WaitForAct(differences.Id, EgaisActStatus.NeedsReview);
            await WaitForAct(rejected.Id, EgaisActStatus.AwaitingTicket);
            await WaitForAct(supplierRefused.Id, EgaisActStatus.AwaitingTicket);
            Require(submittedAccept is { TransportId.Length: > 0 } && submittedAccept.DecisionBy == clerk.User.Id
                && unknown is { TransportId.Length: 0, StatusCode: "utm-outcome-unknown" } && fixture.Posts == 5, "lost POST response and stable submission");

            var replay = differences.Clone();
            var firstDiff = replay.Differences[0];
            replay.Differences.RemoveAt(0);
            firstDiff.ActualQuantity = "1";
            replay.Differences.Add(firstDiff);
            Require((await Submit(replay)).Duplicate, "semantic repeat with reordered lines and quantity formatting");
            var editedDecision = accept.Clone();
            editedDecision.Note = "changed";
            await ExpectErrorAsync(Submit(editedDecision), StatusCode.AlreadyExists);
            editedDecision.Id = NewId();
            await ExpectErrorAsync(Submit(editedDecision), StatusCode.AlreadyExists);
            await ExpectErrorAsync(others.SubmitActAsync(accept, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);

            XNamespace ns = "http://fsrar.ru/WEGAIS/ActTTNSingle_v4";
            Require(DecisionText(accept) == "Accepted" && DecisionText(refuse) == "Rejected"
                && DecisionText(differences) == "Differences", "UTM received all three XML decision types");
            var positions = fixture.ActBody(Guid.Parse(differences.Id)).Element(ns + "Content")!.Elements(ns + "Position").ToArray();
            Require(positions[0].Element(ns + "InformF2RegId")!.Value == "FB-E1" && positions[0].Element(ns + "RealQuantity")!.Value == "1"
                && positions[1].Element(ns + "RealQuantity")!.Value == "0.075"
                && positions[0].Element(ns + "MarkInfo")!.Elements().Single().Value == "FIXTURE-MARK-2",
                "discrepancies use registered positions, exact decimal quantity and refused mark");

            fixture.IssueFinalTicket(Guid.Parse(accept.Id), accepted: true, wrongRegistration: true);
            fixture.IssueSupplierReply(Guid.Parse(differences.Id), accepted: true, wrongSender: true);
            fixture.IssueSupplierReply(Guid.Parse(supplierRefused.Id), accepted: false);
            var transport = await Run(Page(receiptOffset, 20), 1);
            var reconciled = await WaitForAct(differences.Id, EgaisActStatus.AwaitingTicket);
            Require(transport.Result is { ActTicketsApplied: 5, SupplierRepliesApplied: 1 } && reconciled.TransportId.Length != 0
                && (await ReadAct(accept.Id)).Status == EgaisActStatus.AwaitingTicket
                && (await ReadAct(supplierRefused.Id)).Status == EgaisActStatus.AwaitingTicket,
                "transport receipt reconciles a lost POST, wrong registration and sender are ignored, and an early supplier reply is held");

            fixture.IssueFinalTicket(Guid.Parse(accept.Id), accepted: true);
            fixture.IssueFinalTicket(Guid.Parse(refuse.Id), accepted: true);
            fixture.IssueFinalTicket(Guid.Parse(differences.Id), accepted: true);
            fixture.IssueFinalTicket(Guid.Parse(rejected.Id), accepted: false);
            fixture.IssueFinalTicket(Guid.Parse(supplierRefused.Id), accepted: true);
            var final = await Run(Page(receiptOffset, 20), 1);
            Require(final.Result.ActTicketsApplied == 5 && (await ReadAct(accept.Id)).Status == EgaisActStatus.Confirmed
                && (await ReadAct(refuse.Id)).Status == EgaisActStatus.Confirmed
                && (await ReadAct(differences.Id)).Status == EgaisActStatus.AwaitingSupplier
                && (await ReadAct(rejected.Id)).Status == EgaisActStatus.Rejected
                && (await ReadAct(supplierRefused.Id)).Status == EgaisActStatus.SupplierRejected,
                "final receipts are distinguished from transport acknowledgement and early supplier replies take effect");
            var repeatedTickets = await Run(Page(receiptOffset, 20), 1);
            var bill = await Get(refuse.WaybillId);
            Require(fixture.Posts == 5 && repeatedTickets.Result is { ActTicketsApplied: 0, SupplierRepliesApplied: 0 }
                && bill.Summary.Status == EgaisWaybillStatus.DecisionRecorded && bill.Summary.Act.Decision == EgaisActDecision.Refuse,
                "late repeat preserves final decisions without more POST requests");
            Console.WriteLine("EGAIS acts passed: agreement, refusal, quantity and marks discrepancies, lost POST reply, transport and final tickets.");
            await VerifyReceiptsAsync();

            async Task VerifyReceiptsAsync()
            {
                var stock = new Stock.StockClient(admin);
                var cashierStock = new Stock.StockClient(BenchmarkAccess.Authorized(channel, cashier));
                var commercial = new Commercial.CommercialClient(admin);
                var warehouse = Reference("Receiving warehouse");
                var destination = Reference("Second warehouse");
                var bottle = Reference("Fixture bottle");
                var volume = Reference("Fixture volume");
                var supplier = new AddCounterpartyRequest
                {
                    Id = NewId(), Name = "Fixture supplier", SourceSystem = "egais_fixture", SourceId = NewId(), Supplier = true
                };
                await stock.AddWarehouseAsync(warehouse, cancellationToken: token);
                await stock.AddWarehouseAsync(destination, cancellationToken: token);
                await stock.AddProductAsync(bottle, cancellationToken: token);
                await stock.AddProductBarcodeAsync(new AddProductBarcodeRequest
                {
                    ProductId = bottle.Id, Barcode = UtmEmulator.ChequeEan, SourceSystem = "egais_fixture", SourceId = NewId()
                }, cancellationToken: token);
                await stock.AddProductAsync(volume, cancellationToken: token);
                await commercial.AddCounterpartyAsync(supplier, cancellationToken: token);

                // Simulate an existing untraced lot before the first EGAIS receipt classifies this item.
                var legacy = Reference("Pre-EGAIS warehouse");
                await stock.AddWarehouseAsync(legacy, cancellationToken: token);
                await stock.PostReceiptAsync(new PostReceiptRequest
                {
                    DocumentId = NewId(), WarehouseId = legacy.Id,
                    Lines = { new ReceiptLine { ProductId = bottle.Id, QuantityMilli = 1000, UnitCostKopecks = 8500 } }
                }, cancellationToken: token);

                var receipt = new PostEgaisReceiptRequest
                {
                    Connection = Connection, ActId = differences.Id, WarehouseId = warehouse.Id, SupplierId = supplier.Id,
                    Lines =
                    {
                        new EgaisReceiptLineMapping { Identity = "1", ProductId = bottle.Id, StockUnitsPerWaybillUnit = "1", UnitCostKopecks = 10000 },
                        new EgaisReceiptLineMapping { Identity = "2", ProductId = volume.Id, StockUnitsPerWaybillUnit = "10", UnitCostKopecks = 1300,
                            ExpirationDate = "2031-01-01" }
                    }
                };
                await ExpectErrorAsync(cashierInbox.PostReceiptAsync(receipt, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
                foreach (var unavailable in new[] { differences, refuse, rejected, supplierRefused })
                {
                    var attempted = receipt.Clone();
                    attempted.ActId = unavailable.Id;
                    await ExpectErrorAsync(Post(attempted), StatusCode.FailedPrecondition);
                }
                var opening = await cashierStock.SyncStockAsync(new SyncStockRequest { WarehouseId = warehouse.Id }, cancellationToken: token);
                Require(opening.Items.All(item => item.QuantityMilli == 0) && (await ReadAct(differences.Id)).StockReceiptId.Length == 0,
                    "refusal, rejection and pending supplier confirmation leave stock untouched");

                fixture.IssueSupplierReply(Guid.Parse(differences.Id), accepted: true);
                Require((await Run(Page(receiptOffset, 20), 1)).Result.SupplierRepliesApplied == 1
                    && (await ReadAct(differences.Id)) is { Status: EgaisActStatus.Confirmed, StatusCode: "supplier-confirmed" },
                    "the matching supplier confirmation authorizes the reduced lines");
                var bad = receipt.Clone();
                bad.Lines.RemoveAt(0);
                await ExpectErrorAsync(Post(bad), StatusCode.InvalidArgument);
                bad = receipt.Clone();
                bad.Lines[1].StockUnitsPerWaybillUnit = "0.001";
                await ExpectErrorAsync(Post(bad), StatusCode.InvalidArgument);
                bad = receipt.Clone();
                bad.Lines[1].ProductId = NewId();
                await ExpectErrorAsync(Post(bad), StatusCode.NotFound);
                Require((await Balance(bottle.Id, warehouse.Id)).QuantityMilli == 0 && (await ReadAct(differences.Id)).StockReceiptId.Length == 0,
                    "invalid mappings leave no partly posted receipt");

                var identical = receipt.Clone();
                var packedLine = identical.Lines[0];
                identical.Lines.RemoveAt(0);
                packedLine.StockUnitsPerWaybillUnit = "1.00";
                identical.Lines.Add(packedLine);
                var posted = await Task.WhenAll(Post(receipt), others.PostReceiptAsync(identical, cancellationToken: token).ResponseAsync);
                var documentId = posted[0].DocumentId;
                Require(posted.Count(reply => !reply.Duplicate) == 1 && posted.All(reply => reply.DocumentId == documentId)
                    && (await ReadAct(differences.Id)).StockReceiptId == documentId
                    && (await Get(differences.WaybillId)).Summary.Act.StockReceiptId == documentId,
                    "concurrent employees get one linked stock receipt");
                await ExpectErrorAsync(stock.ReverseDocumentAsync(new() { DocumentId = NewId(), ReversesDocumentId = documentId },
                    cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
                await ExpectErrorAsync(stock.PostSupplierReturnAsync(new() { DocumentId = NewId(), OriginalDocumentId = documentId,
                    Lines = { new SaleLine { ProductId = volume.Id, QuantityMilli = 750 } } },
                    cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
                var document = await stock.GetDocumentAsync(new GetDocumentRequest { DocumentId = documentId }, cancellationToken: token);
                var receivedFrom = await stock.GetDocumentCounterpartyAsync(new GetDocumentCounterpartyRequest { DocumentId = documentId },
                    cancellationToken: token);
                Require(document.Kind == InventoryDocumentKind.Receipt && receivedFrom.Counterparty.Id == supplier.Id,
                    "the linked receipt is available as a stock document with its supplier");
                bad = receipt.Clone();
                bad.Lines[0].UnitCostKopecks++;
                await ExpectErrorAsync(Post(bad), StatusCode.AlreadyExists);

                var bottles = await Balance(bottle.Id, warehouse.Id);
                var volumes = await Balance(volume.Id, warehouse.Id);
                Require(bottles.QuantityMilli == 1000 && bottles.Lots.Single() is
                    { EgaisRegistrationId: "TTN-TEST-E", EgaisForm2Id: "FB-E1", EgaisAlcoholCode: "0000000000000000001", EgaisWaybillLine: "1" }
                    && volumes.QuantityMilli == 750 && volumes.Lots.Single() is
                    { EgaisForm2Id: "FB-E2", UnitCostKopecks: 1300, ExpirationDate: "2031-01-01" },
                    "lots use accepted quantities and preserve EGAIS references");
                var delta = await cashierStock.SyncStockAsync(new SyncStockRequest
                {
                    WarehouseId = warehouse.Id, CacheEpoch = opening.CacheEpoch, AfterRevision = opening.NextRevision
                }, cancellationToken: token);
                Require(delta.Items.Single(item => item.ProductId == bottle.Id).QuantityMilli == 1000
                    && delta.Items.Single(item => item.ProductId == volume.Id).QuantityMilli == 750,
                    "cashier stock sync sees the new server balances");
                const string acceptedMark = "FIXTURE-MARK-1";
                const string refusedMark = "FIXTURE-MARK-2";
                var markCheck = await CheckMarks(warehouse.Id, new EgaisMarkScan { Code = $" {acceptedMark} ", ProductId = bottle.Id },
                    new EgaisMarkScan { Code = refusedMark });
                Require(markCheck.Marks[0] is { Code: acceptedMark, Status: EgaisMarkStatus.Available,
                    Form2Id: "FB-E1", AlcoholCode: "0000000000000000001", ParticipantId: "030000100001" }
                    && markCheck.Marks[0].ProductId == bottle.Id && markCheck.Marks[1].Status == EgaisMarkStatus.Unknown,
                    "the accepted mark identifies the lot and the refused mark is absent");
                Require((await CheckMarks(warehouse.Id, new EgaisMarkScan { Code = acceptedMark, ProductId = volume.Id }))
                    .Marks.Single().Status == EgaisMarkStatus.WrongProduct, "a known mark cannot identify another SKU");
                await ExpectErrorAsync(CheckMarks(warehouse.Id, new EgaisMarkScan { Code = acceptedMark },
                    new EgaisMarkScan { Code = acceptedMark + " " }), StatusCode.InvalidArgument);
                await ExpectErrorAsync(CheckMarks(NewId(), new EgaisMarkScan { Code = acceptedMark }), StatusCode.NotFound);
                Require((await cashierStock.GetProductAsync(new GetProductRequest { ProductId = bottle.Id }, cancellationToken: token))
                    .RequiresEgaisMark && !(await cashierStock.GetProductAsync(new GetProductRequest { ProductId = volume.Id },
                    cancellationToken: token)).RequiresEgaisMark, "only the marked SKU needs verification");
                await ExpectErrorAsync(stock.PostSaleAsync(new PostSaleRequest
                {
                    DocumentId = NewId(), WarehouseId = warehouse.Id,
                    Lines = { new SaleLine { ProductId = bottle.Id, QuantityMilli = 1000 } }
                }, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
                await ExpectErrorAsync(cashierStock.SubmitRegisterSaleAsync(new SubmitRegisterSaleRequest
                {
                    ReceiptId = NewId(), RegisterId = NewId(), WarehouseId = warehouse.Id, CacheEpoch = opening.CacheEpoch,
                    Lines = { new SaleLine { ProductId = bottle.Id, QuantityMilli = 1000 } }
                }, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
                Require((await Balance(bottle.Id, warehouse.Id)).QuantityMilli == 1000, "ordinary sale attempts do not change balances");
                var price = await VerifyRegisterPaymentGuardAsync(commercial, stock, warehouse.Id, destination.Id, bottle.Id, acceptedMark, refusedMark);

                fixture.IssueSupplierReply(Guid.Parse(differences.Id), accepted: false);
                Require((await Run(Page(receiptOffset, 20), 1)).Result.SupplierRepliesApplied == 1
                    && (await ReadAct(differences.Id)) is { Status: EgaisActStatus.NeedsReview, StatusCode: "supplier-reply-conflict" }
                    && (await Post(identical)) is { Duplicate: true } repeated && repeated.DocumentId == documentId
                    && (await Balance(bottle.Id, warehouse.Id)).QuantityMilli == 1000,
                    "contradictory supplier responses require review without a second movement");
                var transfer = new PostTransferRequest
                {
                    DocumentId = NewId(), FromWarehouseId = warehouse.Id, ToWarehouseId = destination.Id,
                    Lines = { new StockMovementLine { ProductId = bottle.Id, QuantityMilli = 1000, LotId = bottles.Lots.Single().LotId } }
                };
                await stock.PostTransferAsync(transfer, cancellationToken: token);
                await stock.ReverseDocumentAsync(new() { DocumentId = NewId(), ReversesDocumentId = transfer.DocumentId }, cancellationToken: token);
                Require((await Balance(bottle.Id, destination.Id)).QuantityMilli == 0 &&
                    (await Balance(bottle.Id, warehouse.Id)).Lots.Single().EgaisForm2Id == "FB-E1",
                    "reversing an unreserved transfer preserves the EGAIS source line");
                transfer.DocumentId = NewId();
                await stock.PostTransferAsync(transfer, cancellationToken: token);
                Require((await Balance(bottle.Id, destination.Id)).Lots.Single() is { EgaisForm2Id: "FB-E1", EgaisWaybillLine: "1" },
                    "a stock transfer preserves the EGAIS lot reference");
                Require((await CheckMarks(warehouse.Id, new EgaisMarkScan { Code = acceptedMark })).Marks.Single()
                    .Status == EgaisMarkStatus.OtherWarehouse
                    && (await CheckMarks(destination.Id, new EgaisMarkScan { Code = acceptedMark })).Marks.Single()
                    .Status == EgaisMarkStatus.Available, "a complete lot transfer moves mark availability to its new warehouse");

                // Bring in the historical non-EGAIS lot. A new ordinary receipt must now fail.
                await ExpectErrorAsync(stock.PostReceiptAsync(new PostReceiptRequest
                {
                    DocumentId = NewId(), WarehouseId = warehouse.Id,
                    Lines = { new ReceiptLine { ProductId = bottle.Id, QuantityMilli = 1000 } }
                }, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
                await stock.PostTransferAsync(new()
                {
                    DocumentId = NewId(), FromWarehouseId = legacy.Id, ToWarehouseId = warehouse.Id,
                    Lines = { new StockMovementLine { ProductId = bottle.Id, QuantityMilli = 1000 } }
                }, cancellationToken: token);
                var full = receipt.Clone();
                full.ActId = accept.Id;
                var fullPost = await Post(full);
                Require(!fullPost.Duplicate && (await Balance(bottle.Id, warehouse.Id)).QuantityMilli == 13000
                    && (await Balance(volume.Id, warehouse.Id)).QuantityMilli == 2000,
                    "ordinary acceptance posts the full declared quantities");
                Console.WriteLine("EGAIS stock receipts passed: authorization, supplier decisions, exact quantities, atomic posting, stock sync and lot traceability.");
                await VerifyRegisterAsync(warehouse.Id, destination.Id);
                await VerifyChequeAsync(cashierStock, stock, warehouse.Id, destination.Id, bottle.Id, opening.CacheEpoch, price);
                await VerifyCashCheckoutAsync(cashierStock, warehouse.Id, bottle.Id, price.PriceTypeId);
                await VerifyCardCheckoutAsync(cashierStock, warehouse.Id, price.PriceTypeId);
                await VerifyCardRefundAsync(cashierStock, warehouse.Id, bottle.Id, price.PriceTypeId);
                await VerifyBonusCheckoutAsync(stock, cashierStock, commercial, warehouse.Id, bottle.Id, volume.Id, price.PriceTypeId);
                await VerifyWriteOffAsync();
                Console.WriteLine("EGAIS mark preflight passed: accepted and refused marks, SKU validation, transfer, stock review and sale guards.");

                async Task VerifyWriteOffAsync()
                {
                    await stock.PostTransferAsync(new PostTransferRequest
                    {
                        DocumentId = NewId(), FromWarehouseId = warehouse.Id, ToWarehouseId = destination.Id,
                        Lines = { new StockMovementLine { ProductId = volume.Id, QuantityMilli = 750, LotId = volumes.Lots.Single().LotId } }
                    }, cancellationToken: token);
                    var markedLot = (await Balance(bottle.Id, destination.Id)).Lots.Single();
                    var unmarkedLot = (await Balance(volume.Id, destination.Id)).Lots.Single();
                    var cursor = await cashierStock.SyncStockAsync(new SyncStockRequest { WarehouseId = destination.Id }, cancellationToken: token);
                    var draft = new SubmitEgaisWriteOffRequest
                    {
                        Id = NewId(), Connection = Connection, BusinessDate = Date, WarehouseId = destination.Id,
                        Reason = EgaisWriteOffReason.Shortage,
                        Lines = { new EgaisWriteOffLine { LotId = markedLot.LotId, QuantityMilli = 1000, Marks = { acceptedMark } } }
                    };
                    var invalidId = draft.Clone();
                    invalidId.Id = Guid.NewGuid().ToString();
                    await ExpectErrorAsync(SubmitWriteOff(invalidId), StatusCode.InvalidArgument);
                    await ExpectErrorAsync(SubmitWriteOff(draft), StatusCode.FailedPrecondition);
                    Require(await MarkStatus() == EgaisMarkStatus.Available && fixture.WriteOffPosts == 0,
                        "an unavailable exchange rule leaves the mark and stock unreserved");
                    await exchange.PublishRuleAsync(new IntegrationRule
                    {
                        Id = NewId(), Adapter = "egais-utm", Operation = "send-write-off", EffectiveFrom = Date, Enabled = true
                    }, cancellationToken: token);
                    await ExpectErrorAsync(cashierInbox.SubmitWriteOffAsync(draft, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
                    var invalid = draft.Clone();
                    invalid.Lines[0].Marks.Clear();
                    await ExpectErrorAsync(SubmitWriteOff(invalid), StatusCode.InvalidArgument);
                    invalid.Lines[0].Marks.Add(refusedMark);
                    await ExpectErrorAsync(SubmitWriteOff(invalid), StatusCode.FailedPrecondition);
                    await ExpectErrorAsync(stock.PostWriteOffAsync(new PostWriteOffRequest
                    {
                        DocumentId = NewId(), WarehouseId = destination.Id, Reason = "Fixture local write-off",
                        Lines = { new StockMovementLine { ProductId = bottle.Id, QuantityMilli = 1000, LotId = markedLot.LotId } }
                    }, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);

                    var replies = await Task.WhenAll(SubmitWriteOff(draft), SubmitWriteOff(draft));
                    Require(replies.Count(reply => !reply.Duplicate) == 1, "concurrent submission creates one write-off");
                    var awaiting = await WaitWriteOff(draft, EgaisWriteOffStatus.AwaitingTicket);
                    Require(awaiting.TransportId.Length != 0 && await MarkStatus() == EgaisMarkStatus.Reserved
                        && (await Balance(bottle.Id, destination.Id)).QuantityMilli == 1000 && fixture.WriteOffPosts == 1,
                        "a sent act holds the mark and does not change stock before the final ticket");
                    var egaisExpiry = StockExpiryScenario.Request(destination.Id, bottle.Id, Date, StockExpiryScope.EgaisReferencedLots);
                    var heldExpiry = await stock.GetStockExpiryAsync(egaisExpiry, cancellationToken: token);
                    Require(StockExpiryScenario.Free(heldExpiry) == 0 && heldExpiry.EgaisSourceLineHeldQuantityMilli == 0,
                        "EGAIS write-off lot claim is subtracted; it is not an EGAIS source-line sale hold");
                    var changed = draft.Clone();
                    changed.Note = "Changed parameters";
                    await ExpectErrorAsync(SubmitWriteOff(changed), StatusCode.AlreadyExists);
                    await ExpectErrorAsync(others.SubmitWriteOffAsync(draft, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
                    await ExpectErrorAsync(stock.PostReceiptAsync(new PostReceiptRequest
                    {
                        DocumentId = draft.Id, WarehouseId = destination.Id,
                        Lines = { new ReceiptLine { ProductId = bottle.Id, QuantityMilli = 1000, UnitCostKopecks = 1000 } }
                    }, cancellationToken: token).ResponseAsync, StatusCode.AlreadyExists);
                    await ExpectErrorAsync(stock.PostTransferAsync(new PostTransferRequest
                    {
                        DocumentId = NewId(), FromWarehouseId = destination.Id, ToWarehouseId = warehouse.Id,
                        Lines = { new StockMovementLine { ProductId = bottle.Id, QuantityMilli = 1000, LotId = markedLot.LotId } }
                    }, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
                    fixture.IssueWriteOffTicket(Guid.Parse(draft.Id), final: false, accepted: true);
                    Require(await RefreshWriteOffTickets() == 1 && await MarkStatus() == EgaisMarkStatus.Reserved
                        && (await GetWriteOff(draft)).StockDocumentId.Length == 0, "a document acceptance ticket does not post stock");
                    fixture.IssueWriteOffTicket(Guid.Parse(draft.Id), final: true, accepted: false);
                    Require(await RefreshWriteOffTickets() == 1 && (await GetWriteOff(draft)).Status == EgaisWriteOffStatus.Rejected
                        && await MarkStatus() == EgaisMarkStatus.Available, "a definitive rejection releases the marked stock");
                    Require(StockExpiryScenario.Free(await stock.GetStockExpiryAsync(egaisExpiry, cancellationToken: token)) == 1000,
                        "expiry view sees the released EGAIS write-off lot");

                    var mixed = draft.Clone();
                    mixed.Id = NewId();
                    mixed.Note = "Fixture lost reply";
                    mixed.Reason = EgaisWriteOffReason.Damage;
                    mixed.Lines.Insert(0, new EgaisWriteOffLine { LotId = unmarkedLot.LotId, QuantityMilli = 750 });
                    await SubmitWriteOff(mixed);
                    var uncertain = await WaitWriteOff(mixed, EgaisWriteOffStatus.NeedsReview);
                    Require(uncertain is { TransportId.Length: 0, StatusCode: "utm-outcome-unknown" }
                        && await MarkStatus() == EgaisMarkStatus.Reserved && (await Balance(volume.Id, destination.Id)).QuantityMilli == 750,
                        "a lost POST holds both lots for reconciliation");
                    var replay = mixed.Clone();
                    replay.Lines.Clear();
                    replay.Lines.AddRange(mixed.Lines.Reverse());
                    Require((await SubmitWriteOff(replay)).Duplicate && fixture.WriteOffPosts == 2,
                        "retry with reordered lots returns the same saved act without another POST");
                    XNamespace act = "http://fsrar.ru/WEGAIS/ActWriteOff_v3";
                    XNamespace product = "http://fsrar.ru/WEGAIS/ProductRef_v2";
                    XNamespace common = "http://fsrar.ru/WEGAIS/CommonV3";
                    var sent = fixture.WriteOffBody(Guid.Parse(mixed.Id));
                    var lines = sent.Descendants(act + "Position").ToDictionary(line => (string)line.Descendants(product + "F2RegId").Single());
                    Require((string?)sent.Element(act + "Header")?.Element(act + "TypeWriteOff") == "Порча"
                        && (string?)lines["FB-E1"].Element(act + "Quantity") == "1"
                        && (string?)lines["FB-E1"].Descendants(common + "amc").Single() == acceptedMark
                        && (string?)lines["FB-E2"].Element(act + "Quantity") == "0.075"
                        && lines["FB-E2"].Element(act + "MarkCodeInfo") is null,
                        "UTM receives the original forms, exact volume conversion and mark for the selected warehouse lots");

                    fixture.IssueWriteOffTicket(Guid.Parse(mixed.Id), final: true, accepted: true, wrongOwner: true);
                    Require(await RefreshWriteOffTickets() == 0 && (await GetWriteOff(mixed)).Status == EgaisWriteOffStatus.NeedsReview,
                        "an unrelated participant cannot confirm the held stock");
                    fixture.IssueWriteOffTicket(Guid.Parse(mixed.Id), final: false, accepted: true);
                    Require(await RefreshWriteOffTickets() == 1 && (await GetWriteOff(mixed)).Status == EgaisWriteOffStatus.AwaitingTicket
                        && await MarkStatus() == EgaisMarkStatus.Reserved, "a correlated ticket recovers the missing transport ID");
                    fixture.IssueWriteOffTicket(Guid.Parse(mixed.Id), final: true, accepted: true);
                    Require(await RefreshWriteOffTickets() == 1 && (await GetWriteOff(mixed)) is
                        { Status: EgaisWriteOffStatus.Confirmed, StockDocumentId: var document } && document == mixed.Id
                        && await MarkStatus() == EgaisMarkStatus.WrittenOff, "the final ticket posts the exact write-off and retires its mark");
                    var changedStock = await cashierStock.SyncStockAsync(new SyncStockRequest
                    {
                        WarehouseId = destination.Id, CacheEpoch = cursor.CacheEpoch, AfterRevision = cursor.NextRevision
                    }, cancellationToken: token);
                    Require((await Balance(bottle.Id, destination.Id)).QuantityMilli == 0 && (await Balance(volume.Id, destination.Id)).QuantityMilli == 0
                        && changedStock.Items.Single(item => item.ProductId == bottle.Id).QuantityMilli == 0
                        && changedStock.Items.Single(item => item.ProductId == volume.Id).QuantityMilli == 0
                        && await RefreshWriteOffTickets() == 0 && fixture.WriteOffPosts == 2,
                        "the register sees both new balances and repeated tickets create no additional movements");
                    await ExpectErrorAsync(stock.ReverseDocumentAsync(new ReverseDocumentRequest
                    {
                        DocumentId = NewId(), ReversesDocumentId = mixed.Id
                    }, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
                    var sourceLot = (await Balance(bottle.Id, warehouse.Id)).Lots.Single(lot => lot.EgaisForm2Id == "FB-C1");
                    var part = draft.Clone();
                    part.Id = NewId();
                    part.WarehouseId = warehouse.Id;
                    part.Lines[0].LotId = sourceLot.LotId;
                    part.Lines[0].Marks[0] = UtmEmulator.BonusChequeMark;
                    await SubmitWriteOff(part);
                    await WaitWriteOff(part, EgaisWriteOffStatus.AwaitingTicket);
                    fixture.IssueWriteOffTicket(Guid.Parse(part.Id), final: true, accepted: true);
                    Require(await RefreshWriteOffTickets() == 1
                        && (await CheckMarks(warehouse.Id, new EgaisMarkScan { Code = UtmEmulator.BonusChequeMark },
                            new EgaisMarkScan { Code = UtmEmulator.CancelChequeMark })).Marks.Select(mark => mark.Status)
                            .SequenceEqual(new[] { EgaisMarkStatus.WrittenOff, EgaisMarkStatus.Available }),
                        "partial write-off retires the chosen bottle without invalidating the remaining marks of the same original lot");
                    Console.WriteLine("EGAIS write-off passed: roles, marked and bulk stock, transport recovery, final tickets, exact posting and stock sync.");

                    Task<SubmitEgaisWriteOffReply> SubmitWriteOff(SubmitEgaisWriteOffRequest act) =>
                        inbox.SubmitWriteOffAsync(act, cancellationToken: token).ResponseAsync;

                    Task<EgaisWriteOff> GetWriteOff(SubmitEgaisWriteOffRequest act) =>
                        inbox.GetWriteOffAsync(new GetEgaisWriteOffRequest { Connection = Connection, Id = act.Id }, cancellationToken: token).ResponseAsync;

                    async Task<EgaisWriteOff> WaitWriteOff(SubmitEgaisWriteOffRequest act, EgaisWriteOffStatus target)
                    {
                        while (true)
                        {
                            var current = await GetWriteOff(act);
                            if (current.Status == target)
                            {
                                return current;
                            }
                            Require(current.Status == EgaisWriteOffStatus.Queued, $"write-off reached {current.Status} ({current.StatusCode}) instead of {target}");
                            await Task.Delay(TimeSpan.FromMilliseconds(70), token);
                        }
                    }

                    async Task<int> RefreshWriteOffTickets()
                    {
                        var offset = receiptOffset;
                        var applied = 0;
                        while (true)
                        {
                            var page = (await Run(Page(offset, 20), 1)).Result;
                            applied += page.WriteOffTicketsApplied;
                            if (!page.HasMore)
                            {
                                return applied;
                            }
                            offset = page.NextOffset;
                        }
                    }

                    async Task<EgaisMarkStatus> MarkStatus() => (await CheckMarks(destination.Id,
                        new EgaisMarkScan { Code = acceptedMark })).Marks.Single().Status;
                }

                static AddReferenceRequest Reference(string name) =>
                    new() { Id = NewId(), Name = name, SourceSystem = "egais_fixture", SourceId = NewId() };

                Task<PostEgaisReceiptReply> Post(PostEgaisReceiptRequest request) =>
                    inbox.PostReceiptAsync(request, cancellationToken: token).ResponseAsync;

                Task<GetBalanceReply> Balance(string product, string location) =>
                    stock.GetBalanceAsync(new GetBalanceRequest { WarehouseId = location, ProductId = product }, cancellationToken: token).ResponseAsync;

                Task<CheckEgaisMarksReply> CheckMarks(string location, params EgaisMarkScan[] scans) =>
                    cashierStock.CheckEgaisMarksAsync(new CheckEgaisMarksRequest { WarehouseId = location, Marks = { scans } },
                        cancellationToken: token).ResponseAsync;
            }

            string DecisionText(SubmitEgaisActRequest request) =>
                fixture.ActBody(Guid.Parse(request.Id)).Element(ns + "Header")!.Element(ns + "IsAccept")!.Value;

            SubmitEgaisActRequest Decision(string suffix, EgaisActDecision choice) => new()
            {
                Id = NewId(), Connection = Connection, BusinessDate = Date, Decision = choice, ChangeOwnership = false,
                WaybillId = bills.Waybills.Single(waybill => waybill.Number == "BILL-" + suffix).Id
            };

            Task<SubmitEgaisActReply> Submit(SubmitEgaisActRequest request) => inbox.SubmitActAsync(request, cancellationToken: token).ResponseAsync;

            Task<EgaisAct> ReadAct(string id) => inbox.GetActAsync(new GetEgaisActRequest { Connection = Connection, Id = id },
                cancellationToken: token).ResponseAsync;

            async Task<EgaisAct> WaitForAct(string id, EgaisActStatus expected)
            {
                while (true)
                {
                    var act = await ReadAct(id);
                    if (act.Status != EgaisActStatus.Queued)
                    {
                        Require(act.Status == expected, $"expected {expected}, got {act.Status}/{act.StatusCode}");
                        return act;
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(70), token);
                }
            }
        }

        async Task<RegisterSalePricing> VerifyRegisterPaymentGuardAsync(Commercial.CommercialClient commercial, Stock.StockClient stock, string warehouse,
            string destination, string product, string acceptedMark, string refusedMark)
        {
            var priceType = new AddReferenceRequest
            {
                Id = NewId(), Name = "Fixture EGAIS retail", SourceSystem = "egais_fixture", SourceId = NewId()
            };
            await commercial.AddPriceTypeAsync(priceType, cancellationToken: token);
            var vat = new VatRate
            {
                Id = NewId(), Code = "egais-" + NewId(), Name = "Fixture EGAIS VAT", SourceSystem = "egais_fixture",
                SourceId = NewId(), Treatment = VatTreatment.Rate, RateBasisPoints = 2000, EffectiveFrom = Date
            };
            await commercial.AddVatRateAsync(vat, cancellationToken: token);
            var price = new ProductPrice
            {
                Id = NewId(), ProductId = product, PriceTypeId = priceType.Id, SourceSystem = "egais_fixture", SourceId = NewId(),
                VatCode = vat.Code, IncludesVat = true, AmountKopecks = 15000, EffectiveFrom = Date
            };
            await commercial.SetProductPriceAsync(price, cancellationToken: token);

            var file = Path.GetTempFileName();
            try
            {
                var cache = new StockCache(file);
                using var register = await RegisterSession.SignInRegisterAsync(address.ToString(), cashier.User.Login, cashierPassword, cache, token);
                await register.SyncCatalogAsync(cache, token);
                var priceDate = new DateOnly(2030, 1, 1);
                var basket = new SaleBasket(cache, register.Origin, priceType.Id, priceDate, warehouse);
                basket.AddProduct(product, 1000);
                Require((await register.ScanEgaisMarkAsync(basket, refusedMark, token)).Status == EgaisMarkStatus.Unknown
                    && basket.Lines.Single().EgaisMarks is null, "an unknown mark leaves the basket unchanged");
                Require((await register.ScanEgaisMarkAsync(basket, acceptedMark, token)).Status == EgaisMarkStatus.Available
                    && basket.Lines.Single() is { QuantityMilli: 1000, EgaisMarks.Count: 1 }, "scanner fills an existing pending bottle");
                try
                {
                    await register.ScanEgaisMarkAsync(basket, acceptedMark, token);
                    throw new InvalidOperationException("The same mark was scanned twice into a basket.");
                }
                catch (BasketException error) when (error.Error == BasketError.EgaisMarkDuplicate)
                {
                }
                basket.SetQuantity(product, 2000);
                await ExpectErrorAsync(register.ReserveEgaisSaleAsync(basket, Guid.CreateVersion7(), token), StatusCode.InvalidArgument);
                basket.SetQuantity(product, 1000);
                cache.HoldBasket(basket, warehouse, register.User);
                var held = cache.ListHeldBaskets(register.Origin, register.User).Single();
                basket = new StockCache(file).OpenHeldBasket(register.Origin, register.User, held.Id, held.Revision, priceDate);
                Require(basket.Lines.Single().EgaisMarks!.SequenceEqual(new[] { acceptedMark }), "held receipt restores the scanned mark");

                var otherPassword = Guid.NewGuid().ToString("N");
                var other = await EmployeeAsync("cashier", otherPassword);
                var otherCache = new StockCache(file + ".other");
                using var second = await RegisterSession.SignInRegisterAsync(address.ToString(), other.User.Login, otherPassword, otherCache, token);
                await second.SyncCatalogAsync(otherCache, token);
                var competing = new SaleBasket(otherCache, second.Origin, priceType.Id, priceDate, warehouse);
                Require((await second.ScanEgaisMarkAsync(competing, acceptedMark, token)).Status == EgaisMarkStatus.Available
                    && competing.Lines.Single() is { QuantityMilli: 1000, EgaisMarks.Count: 1 }, "a mark identifies and adds the bottle");

                var firstAttempt = Guid.CreateVersion7();
                var secondAttempt = Guid.CreateVersion7();
                var leases = await Task.WhenAll(register.ReserveEgaisSaleAsync(basket, firstAttempt, token),
                    second.ReserveEgaisSaleAsync(competing, secondAttempt, token));
                Require(leases.Count(lease => lease.ExpiresAtUnixSeconds > 0) == 1
                    && leases.Single(lease => lease.ExpiresAtUnixSeconds == 0).Marks.Single().Status == EgaisMarkStatus.Reserved,
                    "concurrent registers cannot both reserve the same mark");
                var firstWon = leases[0].ExpiresAtUnixSeconds > 0;
                var winner = firstWon ? register : second;
                var loser = firstWon ? second : register;
                var reserved = firstWon ? basket : competing;
                var waiting = firstWon ? competing : basket;
                var winningAttempt = firstWon ? firstAttempt : secondAttempt;
                var waitingAttempt = firstWon ? secondAttempt : firstAttempt;
                Require((await winner.ReserveEgaisSaleAsync(reserved, winningAttempt, token)).Equals(leases.Single(lease => lease.ExpiresAtUnixSeconds > 0)),
                    "identical retry preserves the deadline");
                await ExpectErrorAsync(winner.ReserveEgaisSaleAsync(reserved, Guid.CreateVersion7(), token), StatusCode.AlreadyExists);
                await ExpectErrorAsync(loser.ReleaseEgaisSaleAsync(reserved, winningAttempt, token), StatusCode.PermissionDenied);
                await ExpectErrorAsync(stock.PostTransferAsync(new PostTransferRequest
                {
                    DocumentId = NewId(), FromWarehouseId = warehouse, ToWarehouseId = destination,
                    Lines = { new StockMovementLine { ProductId = product, QuantityMilli = 1000 } }
                }, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
                var saleExpiry = StockExpiryScenario.Request(warehouse, product, Date, StockExpiryScope.EgaisReferencedLots);
                var heldExpiry = await stock.GetStockExpiryAsync(saleExpiry, cancellationToken: token);
                Require(heldExpiry.EgaisSourceLineHeldQuantityMilli >= 1000,
                    "an active EGAIS mark lease excludes its locked source line from the expiry buckets");
                await winner.ReleaseEgaisSaleAsync(reserved, winningAttempt, token);
                var releasedExpiry = await stock.GetStockExpiryAsync(saleExpiry, cancellationToken: token);
                Require(releasedExpiry.EgaisSourceLineHeldQuantityMilli == 0
                    && StockExpiryScenario.Free(releasedExpiry) - StockExpiryScenario.Free(heldExpiry)
                        == heldExpiry.EgaisSourceLineHeldQuantityMilli,
                    "the same EGAIS source line returns to the expiry buckets after release");
                await ExpectErrorAsync(winner.ReserveEgaisSaleAsync(reserved, winningAttempt, token), StatusCode.FailedPrecondition);
                var nextAttempt = Guid.CreateVersion7();
                var next = await winner.ReserveEgaisSaleAsync(reserved, nextAttempt, token);
                await winner.ReleaseEgaisSaleAsync(reserved, winningAttempt, token);
                Require(next.ExpiresAtUnixSeconds > 0 && (await loser.ReserveEgaisSaleAsync(waiting, waitingAttempt, token))
                    .Marks.Single().Status == EgaisMarkStatus.Reserved, "a late release cannot cancel a newer attempt on the same receipt");
                await winner.ReleaseEgaisSaleAsync(reserved, nextAttempt, token);
                Require((await loser.ReserveEgaisSaleAsync(waiting, waitingAttempt, token)).ExpiresAtUnixSeconds > 0,
                    "the other cashier can reserve a released mark");
                await loser.ReleaseEgaisSaleAsync(waiting, waitingAttempt, token);

                var fiscal = new CashFiscalEmulator(file + ".fiscal");
                var terminal = new CardTerminalEmulator(file + ".terminal");
                await ExpectVerificationAsync(cache.SaveCashSaleAsync(basket, warehouse, register.User, 15000, fiscal, token));
                await ExpectVerificationAsync(cache.PayByCardAsync(basket, warehouse, register.User, fiscal, terminal, token));
                Require(cache.FindCashReceipt(basket.ReceiptId) is null && cache.FindPendingCardSale(register.Origin, register.User.Id) is null
                    && !File.Exists(file + ".terminal"), "cash and card guards leave no receipt, payment intent or terminal operation");
                Console.WriteLine("EGAIS cashier scan and reservation passed: held scan, absent and repeated marks, competing registers, release and replay.");
            }
            finally
            {
                foreach (var suffix in new[] { "", "-wal", "-shm", ".fiscal", ".terminal", ".other", ".other-wal", ".other-shm" })
                {
                    File.Delete(file + suffix);
                }
            }
            return new RegisterSalePricing
            {
                PriceTypeId = priceType.Id, Lines = { new RegisterSaleLinePricing
                {
                    ProductId = product, PriceId = price.Id, VatRateBasisPoints = 2000, TotalKopecks = 15000, VatKopecks = 2500
                } }
            };

            static async Task ExpectVerificationAsync(Task payment)
            {
                try
                {
                    await payment;
                }
                catch (CashPaymentException error) when (error.Error == CashPaymentError.EgaisVerificationRequired)
                {
                    return;
                }
                throw new InvalidOperationException("The register must require EGAIS verification before taking payment.");
            }
        }

        async Task VerifyChequeAsync(Stock.StockClient unbound, Stock.StockClient supervisor, string warehouse, string otherWarehouse,
            string product, string epoch, RegisterSalePricing price)
        {
            var registerId = NewId();
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var bound = await accounts.LoginAsync(new LoginRequest
            {
                Login = cashier.User.Login, Password = cashierPassword, RegisterId = registerId,
                RegisterReceiptPublicKey = ByteString.CopyFrom(key.ExportSubjectPublicKeyInfo())
            }, cancellationToken: token);
            var stock = new Stock.StockClient(BenchmarkAccess.Authorized(channel, bound));
            var first = await Prepare(UtmEmulator.ChequeMark, 1);
            await ExpectErrorAsync(unbound.SubmitEgaisSaleChequeAsync(first, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
            await ExpectErrorAsync(Send(first), StatusCode.FailedPrecondition);
            Require(fixture.Cheques.Count == 0, "an unopened sale rule sends no cheque");
            await exchange.PublishRuleAsync(new IntegrationRule
            {
                Id = NewId(), Adapter = "egais-utm", Operation = "submit-sale-cheque", Enabled = true, EffectiveFrom = "2000-01-01"
            }, cancellationToken: token);
            var wrongPrice = first.Clone();
            wrongPrice.Pricing.Lines[0].TotalKopecks++;
            await ExpectErrorAsync(Send(wrongPrice), StatusCode.FailedPrecondition);
            Require(fixture.Cheques.Count == 0, "a price different from the catalog quotation sends no cheque");
            var refused = await Send(first);
            Require(refused is { Status: EgaisSaleChequeStatus.Rejected, ResultCode: "utm-invalid-marks" }
                && (await Send(first)).Equals(refused) && fixture.Cheques.Count == 1, "invalid marks preserve the rejection on retry");
            var online = await Prepare(UtmEmulator.ChequeMark, 4);
            Require(await Send(online) is { Status: EgaisSaleChequeStatus.Rejected, ResultCode: "utm-online-rejected" },
                "online rejection is definitive and allows a new reservation");

            var approved = await Prepare(UtmEmulator.ChequeMark, 2);
            var competing = await Task.WhenAll(Send(approved), Send(approved));
            Require(competing.Any(result => result.Status == EgaisSaleChequeStatus.Signed)
                && competing.All(result => result.Status is EgaisSaleChequeStatus.Signed or EgaisSaleChequeStatus.Sending),
                "concurrent cheque submission has one eventual signature");
            var signature = await Read(approved);
            Require(signature is { Status: EgaisSaleChequeStatus.Signed, ResultCode: "utm-signed",
                    VerificationUrl: UtmEmulator.ChequeUrl, Signature: UtmEmulator.ChequeSignature }
                && (await Send(approved)).Equals(signature) && fixture.Cheques.Count == 3, "signature is retained without another POST");
            await ExpectErrorAsync(Release(approved), StatusCode.FailedPrecondition);
            var changed = approved.Clone();
            changed.FiscalDocumentNumber++;
            await ExpectErrorAsync(Send(changed), StatusCode.AlreadyExists);

            var sale = Fiscalized(approved, UtmEmulator.ChequeMark);
            await ExpectErrorAsync(Post(Fiscalized(first, UtmEmulator.ChequeMark)), StatusCode.FailedPrecondition);
            await ExpectErrorAsync(unbound.SubmitRegisterSaleAsync(sale, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
            var wrongFiscalNumber = sale.Clone();
            wrongFiscalNumber.EgaisConfirmation.FiscalDocumentNumber++;
            await ExpectErrorAsync(Post(wrongFiscalNumber), StatusCode.FailedPrecondition);
            var wrongWarehouse = sale.Clone();
            wrongWarehouse.WarehouseId = otherWarehouse;
            await ExpectErrorAsync(Post(wrongWarehouse), StatusCode.FailedPrecondition);
            var wrongMark = sale.Clone();
            wrongMark.EgaisConfirmation.Marks[0].Code = UtmEmulator.SecondChequeMark;
            await ExpectErrorAsync(Post(wrongMark), StatusCode.FailedPrecondition);
            Require(!(await Read(approved)).StockPosted, "invalid fiscal confirmations leave the signed checkout unposted");
            var posted = await Task.WhenAll(Post(sale), Post(sale));
            Require(posted.Count(reply => !reply.Duplicate) == 1 && posted.All(reply => reply.DocumentId == sale.ReceiptId)
                && posted[0].JournalSequence == posted[1].JournalSequence && (await Read(approved)).StockPosted,
                "a verified fiscal sale posts stock and a single journal event");
            var balance = await supervisor.GetBalanceAsync(new GetBalanceRequest { WarehouseId = warehouse, ProductId = product }, cancellationToken: token);
            Require(balance.QuantityMilli == 12000 && balance.Lots.Count == 2
                && balance.Lots.Single(lot => lot.EgaisForm2Id == "").QuantityMilli == 1000
                && balance.Lots.Single(lot => lot.EgaisForm2Id == "FB-C1").QuantityMilli == 11000,
                "the marked sale spends its source line even with an older lot for the same product");
            var checks = await stock.CheckEgaisMarksAsync(new CheckEgaisMarksRequest
            {
                WarehouseId = warehouse, Marks =
                {
                    new EgaisMarkScan { Code = UtmEmulator.ChequeMark }, new EgaisMarkScan { Code = UtmEmulator.SecondChequeMark }
                }
            }, cancellationToken: token);
            Require(checks.Marks[0].Status == EgaisMarkStatus.Sold && checks.Marks[1].Status == EgaisMarkStatus.Available,
                "a posted sale distinguishes the sold bottle from the remaining marks of its lot");
            await ExpectErrorAsync(supervisor.ReverseDocumentAsync(new ReverseDocumentRequest
            {
                DocumentId = NewId(), ReversesDocumentId = sale.ReceiptId
            }, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
            await ExpectErrorAsync(supervisor.PostCustomerReturnAsync(new PostStockReturnRequest
            {
                DocumentId = NewId(), OriginalDocumentId = sale.ReceiptId,
                Lines = { new SaleLine { ProductId = product, QuantityMilli = 1000 } }
            }, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
            var manager = new Stock.StockClient(BenchmarkAccess.Authorized(channel, await EmployeeAsync("manager")));
            await ExpectErrorAsync(manager.ApproveRegisterReturnAsync(new ApproveRegisterReturnRequest
            {
                CashierId = cashier.User.Id, Receipt = new SubmitRegisterReturnRequest
                {
                    ReceiptId = NewId(), RegisterId = registerId, OriginalReceiptId = sale.ReceiptId, CacheEpoch = epoch,
                    TotalKopecks = 15000, VatKopecks = 2500, Lines = { new SaleLine { ProductId = product, QuantityMilli = 1000 } }
                }
            }, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);

            var uncertain = await Prepare(UtmEmulator.SecondChequeMark, 2);
            await ExpectErrorAsync(Send(uncertain), StatusCode.AlreadyExists);
            uncertain.FiscalDocumentNumber++;
            var interrupted = await Send(uncertain);
            Require(interrupted is { Status: EgaisSaleChequeStatus.Unknown, ResultCode: "utm-reply-unavailable" }
                && (await Send(uncertain)).Equals(interrupted) && (await Read(uncertain)).Equals(interrupted) && fixture.Cheques.Count == 4,
                "response lost after receiving the XML keeps an unknown outcome without resending");
            await ExpectErrorAsync(Post(Fiscalized(uncertain, UtmEmulator.SecondChequeMark)), StatusCode.FailedPrecondition);
            await ExpectErrorAsync(Release(uncertain), StatusCode.FailedPrecondition);
            var reserveAgain = new ReserveEgaisSaleRequest
            {
                ReceiptId = NewId(), RegisterId = registerId, WarehouseId = warehouse, CacheEpoch = epoch, ReservationId = NewId(),
                Lines = { new SaleLine { ProductId = product, QuantityMilli = 1000 } },
                Marks = { new EgaisMarkScan { Code = UtmEmulator.SecondChequeMark, ProductId = product } }
            };
            Require((await stock.ReserveEgaisSaleAsync(reserveAgain, cancellationToken: token)).Marks.Single().Status
                == EgaisMarkStatus.Reserved, "a cheque of unknown outcome keeps its mark reserved");

            XNamespace envelope = "http://fsrar.ru/WEGAIS/WB_DOC_SINGLE_01";
            XNamespace cheque = "http://fsrar.ru/WEGAIS/ChequeV3";
            var sent = fixture.Cheques.ElementAt(2);
            var document = sent.Element(envelope + "Document")!.Element(envelope + "ChequeV3")!;
            var header = document.Element(cheque + "Header")!;
            var bottle = document.Element(cheque + "Content")!.Elements().Single();
            Require(sent.Name == envelope + "Documents" && (string?)sent.Attribute("Version") == "1.0"
                && (string?)sent.Element(envelope + "Owner")?.Element(envelope + "FSRAR_ID") == "030000100001"
                && (string?)document.Element(cheque + "Identity") == approved.ReceiptId
                && (string?)header.Element(cheque + "Type") == "Продажа"
                && (string?)header.Element(cheque + "Kassa") == approved.FiscalRegisterNumber
                && (int?)header.Element(cheque + "Shift") == 11 && (int?)header.Element(cheque + "Number") == 2
                && bottle.Name == cheque + "Bottle" && (string?)bottle.Element(cheque + "Barcode") == UtmEmulator.ChequeMark
                && (string?)bottle.Element(cheque + "EAN") == UtmEmulator.ChequeEan && (string?)bottle.Element(cheque + "Price") == "150.00",
                "the UTM received the marked bottle, fiscal coordinates, verified price and participant in the published schema");
            await ExpectErrorAsync(Cancel(approved), StatusCode.FailedPrecondition);
            await ExpectErrorAsync(Cancel(uncertain), StatusCode.FailedPrecondition);
            var unsignedCancellation = await Prepare(UtmEmulator.UncertainCancellationMark, 5);
            Require((await Send(unsignedCancellation)).Status == EgaisSaleChequeStatus.Signed, "the reversal uncertainty fixture first signs a sale");
            var cancellation = await Cancel(unsignedCancellation);
            Require(cancellation is { Status: EgaisSaleChequeStatus.Signed, CancellationStatus: EgaisSaleChequeStatus.Unknown,
                CancellationDocumentNumber: >= 2_000_000_000 } && (await Cancel(unsignedCancellation)).Equals(cancellation)
                && (await Read(unsignedCancellation)).Equals(cancellation) && fixture.Cheques.Count == 6,
                "a lost virtual-return response remains queryable without another UTM call");
            await ExpectErrorAsync(Post(Fiscalized(unsignedCancellation, UtmEmulator.UncertainCancellationMark)), StatusCode.FailedPrecondition);
            var reserved = await stock.CheckEgaisMarksAsync(new CheckEgaisMarksRequest
            {
                WarehouseId = warehouse, Marks = { new EgaisMarkScan { Code = UtmEmulator.UncertainCancellationMark } }
            }, cancellationToken: token);
            Require(reserved.Marks.Single().Status == EgaisMarkStatus.Reserved, "an uncertain reversal keeps the sale mark frozen");
            Console.WriteLine("EGAIS ChequeV3 passed: rule, price, XML, rejection, signature, request replay and lost reply.");
            Console.WriteLine("EGAIS stock posting passed: fiscal binding, exactly-once posting, original lot, other marks and return guards.");
            await VerifyFiscalReturnAsync();

            async Task VerifyFiscalReturnAsync()
            {
                var before = fixture.Cheques.Count;
                var draft = Return(sale.ReceiptId, 6);
                var wrong = draft.Clone();
                wrong.EgaisConfirmation.Marks[0].Code = UtmEmulator.SecondChequeMark;
                await ExpectErrorAsync(Approve(wrong), StatusCode.FailedPrecondition);
                wrong = draft.Clone();
                wrong.TotalKopecks++;
                await ExpectErrorAsync(Approve(wrong), StatusCode.FailedPrecondition);
                await ExpectErrorAsync(SendReturn(draft), StatusCode.PermissionDenied);
                draft.ApprovalId = (await Approve(draft)).Id;
                await ExpectErrorAsync(unbound.SubmitEgaisReturnChequeAsync(draft, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
                await ExpectErrorAsync(PostReturn(draft), StatusCode.FailedPrecondition);
                var refused = await SendReturn(draft);
                Require(refused.Status == EgaisSaleChequeStatus.Rejected && (await ReadReturn(draft)).Equals(refused)
                    && (await SendReturn(draft)).Equals(refused) && fixture.Cheques.Count == before + 1,
                    "a refused fiscal return retains the original sale and is not resubmitted");

                var accepted = Return(sale.ReceiptId, 6);
                accepted.ApprovalId = (await Approve(accepted)).Id;
                var signed = await SendReturn(accepted);
                Require(signed is { Status: EgaisSaleChequeStatus.Signed, StockPosted: false }
                    && (await ReadReturn(accepted)).Equals(signed) && (await ReadReturnedBalance()).QuantityMilli == balance.QuantityMilli
                    && await State() == EgaisMarkStatus.Sold,
                    "before fiscal confirmation a signed return keeps the sold mark and stock unchanged");
                var edited = accepted.Clone();
                edited.EgaisConfirmation.FiscalDocumentNumber++;
                await ExpectErrorAsync(SendReturn(edited), StatusCode.AlreadyExists);
                await ExpectErrorAsync(PostReturn(edited), StatusCode.PermissionDenied);
                XNamespace ck = "http://fsrar.ru/WEGAIS/ChequeV3";
                var returnedXml = fixture.Cheques.Last().Descendants(ck + "Header").Single();
                var returnedBottle = fixture.Cheques.Last().Descendants(ck + "Bottle").Single();
                Require((string?)returnedXml.Element(ck + "Type") == "Возврат" && (int?)returnedXml.Element(ck + "Number") == 6
                    && (string?)returnedBottle.Element(ck + "Barcode") == UtmEmulator.ChequeMark
                    && (string?)returnedBottle.Element(ck + "Price") == "150.00",
                    "the return XML uses the actual fiscal number and preserves the exact original mark and bottle price");
                var replies = await Task.WhenAll(PostReturn(accepted), PostReturn(accepted));
                var restored = await ReadReturnedBalance();
                Require(replies.Count(reply => !reply.Duplicate) == 1 && replies[0].JournalSequence == replies[1].JournalSequence
                    && (await ReadReturn(accepted)).StockPosted && await State() == EgaisMarkStatus.Available
                    && restored.QuantityMilli == balance.QuantityMilli + 1000
                    && restored.Lots.Single(lot => lot.EgaisForm2Id == "").QuantityMilli == 1000
                    && restored.Lots.Single(lot => lot.EgaisForm2Id == "FB-C1").QuantityMilli == 12000,
                    "fiscal posting restores the bottle once to its original lot and makes its mark available");
                await ExpectErrorAsync(Approve(Return(sale.ReceiptId, 7)), StatusCode.FailedPrecondition);
                await ExpectErrorAsync(supervisor.ReverseDocumentAsync(new ReverseDocumentRequest
                {
                    DocumentId = NewId(), ReversesDocumentId = accepted.ReceiptId
                }, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);

                var resale = await Prepare(UtmEmulator.ChequeMark, 7);
                Require((await Send(resale)).Status == EgaisSaleChequeStatus.Signed, "the returned mark can receive a new sale signature");
                await Post(Fiscalized(resale, UtmEmulator.ChequeMark));
                Require((await Read(approved)).StockPosted && await State() == EgaisMarkStatus.Sold,
                    "a new sale of the returned bottle retains the history of the original sale");
                var lost = Return(resale.ReceiptId, 8);
                lost.ApprovalId = (await Approve(lost)).Id;
                var unknown = await SendReturn(lost);
                Require(unknown is { Status: EgaisSaleChequeStatus.Unknown, StockPosted: false }
                    && (await SendReturn(lost)).Equals(unknown) && fixture.Cheques.Count == before + 4,
                    "a lost UTM reply is recorded and never causes an automatic duplicate submission");
                await ExpectErrorAsync(PostReturn(lost), StatusCode.FailedPrecondition);
                var concurrent = Return(resale.ReceiptId, 9);
                concurrent.ApprovalId = (await Approve(concurrent)).Id;
                await ExpectErrorAsync(SendReturn(concurrent), StatusCode.FailedPrecondition);
                Require(await State() == EgaisMarkStatus.Sold && (await ReadReturnedBalance()).QuantityMilli == balance.QuantityMilli,
                    "an uncertain return blocks competing refunds and does not restore stock");
                Console.WriteLine("EGAIS fiscal return passed: manager approval, original mark and lot, UTM refusal and replay, resale and uncertain return.");

                SubmitRegisterReturnRequest Return(string original, int number) => new()
                {
                    ReceiptId = NewId(), RegisterId = registerId, OriginalReceiptId = original, CacheEpoch = epoch,
                    TotalKopecks = 15000, VatKopecks = 2500, Lines = { new SaleLine { ProductId = product, QuantityMilli = 1000 } },
                    EgaisConfirmation = new RegisterEgaisReturnConfirmation
                    {
                        FiscalRegisterNumber = approved.FiscalRegisterNumber, FiscalShiftNumber = approved.FiscalShiftNumber,
                        FiscalDocumentNumber = number, Marks = { new EgaisMarkScan { Code = UtmEmulator.ChequeMark, ProductId = product } }
                    }
                };
                Task<RegisterReturnApproval> Approve(SubmitRegisterReturnRequest request) =>
                    manager.ApproveRegisterReturnAsync(new ApproveRegisterReturnRequest { CashierId = cashier.User.Id, Receipt = request },
                        cancellationToken: token).ResponseAsync;
                Task<EgaisReturnCheque> SendReturn(SubmitRegisterReturnRequest request) =>
                    stock.SubmitEgaisReturnChequeAsync(request, cancellationToken: token).ResponseAsync;
                Task<SubmitRegisterSaleReply> PostReturn(SubmitRegisterReturnRequest request) =>
                    stock.SubmitRegisterReturnAsync(request, cancellationToken: token).ResponseAsync;
                Task<EgaisReturnCheque> ReadReturn(SubmitRegisterReturnRequest request) =>
                    stock.GetEgaisReturnChequeAsync(new GetEgaisReturnChequeRequest
                    {
                        ReceiptId = request.ReceiptId, RegisterId = request.RegisterId, CacheEpoch = request.CacheEpoch
                    }, cancellationToken: token).ResponseAsync;
                Task<GetBalanceReply> ReadReturnedBalance() => supervisor.GetBalanceAsync(new GetBalanceRequest
                {
                    WarehouseId = warehouse, ProductId = product
                }, cancellationToken: token).ResponseAsync;
                async Task<EgaisMarkStatus> State() => (await stock.CheckEgaisMarksAsync(new CheckEgaisMarksRequest
                {
                    WarehouseId = warehouse, Marks = { new EgaisMarkScan { Code = UtmEmulator.ChequeMark } }
                }, cancellationToken: token)).Marks.Single().Status;
            }

            SubmitRegisterSaleRequest Fiscalized(SubmitEgaisSaleChequeRequest request, string mark) => new()
            {
                ReceiptId = request.ReceiptId, RegisterId = registerId, WarehouseId = warehouse, CacheEpoch = epoch, Pricing = price.Clone(),
                Lines = { new SaleLine { ProductId = product, QuantityMilli = 1000 } },
                EgaisConfirmation = new RegisterEgaisFiscalConfirmation
                {
                    ReservationId = request.ReservationId, FiscalRegisterNumber = request.FiscalRegisterNumber,
                    FiscalShiftNumber = request.FiscalShiftNumber, FiscalDocumentNumber = request.FiscalDocumentNumber,
                    Marks = { new EgaisMarkScan { Code = mark, ProductId = product } }
                }
            };

            Task<SubmitRegisterSaleReply> Post(SubmitRegisterSaleRequest request) =>
                stock.SubmitRegisterSaleAsync(request, cancellationToken: token).ResponseAsync;

            async Task<SubmitEgaisSaleChequeRequest> Prepare(string mark, int number)
            {
                var reservation = new ReserveEgaisSaleRequest
                {
                    ReceiptId = NewId(), RegisterId = registerId, WarehouseId = warehouse, CacheEpoch = epoch, ReservationId = NewId(),
                    Lines = { new SaleLine { ProductId = product, QuantityMilli = 1000 } },
                    Marks = { new EgaisMarkScan { Code = mark, ProductId = product } }
                };
                Require((await stock.ReserveEgaisSaleAsync(reservation, cancellationToken: token)).ExpiresAtUnixSeconds > 0,
                    "checkout starts from an active mark reservation");
                return new SubmitEgaisSaleChequeRequest
                {
                    ReceiptId = reservation.ReceiptId, RegisterId = registerId, CacheEpoch = epoch, ReservationId = reservation.ReservationId,
                    Connection = Connection, FiscalRegisterNumber = "ChequeRegister1", FiscalShiftNumber = 11,
                    FiscalDocumentNumber = number, Pricing = price.Clone()
                };
            }

            Task<EgaisSaleCheque> Send(SubmitEgaisSaleChequeRequest request) =>
                stock.SubmitEgaisSaleChequeAsync(request, cancellationToken: token).ResponseAsync;

            Task<EgaisSaleCheque> Read(SubmitEgaisSaleChequeRequest request) => stock.GetEgaisSaleChequeAsync(new GetEgaisSaleChequeRequest
            {
                ReceiptId = request.ReceiptId, RegisterId = request.RegisterId, CacheEpoch = request.CacheEpoch, ReservationId = request.ReservationId
            }, cancellationToken: token).ResponseAsync;

            Task<EgaisSaleCheque> Cancel(SubmitEgaisSaleChequeRequest request) => stock.CancelEgaisSaleChequeAsync(new CancelEgaisSaleChequeRequest
            {
                ReceiptId = request.ReceiptId, RegisterId = request.RegisterId, CacheEpoch = request.CacheEpoch, ReservationId = request.ReservationId,
                FiscalRegisterNumber = request.FiscalRegisterNumber, FiscalShiftNumber = request.FiscalShiftNumber,
                NextFiscalDocumentNumber = request.FiscalDocumentNumber
            }, cancellationToken: token).ResponseAsync;

            Task Release(SubmitEgaisSaleChequeRequest request) => stock.ReleaseEgaisSaleAsync(new ReleaseEgaisSaleRequest
            {
                ReceiptId = request.ReceiptId, RegisterId = request.RegisterId, CacheEpoch = request.CacheEpoch, ReservationId = request.ReservationId
            }, cancellationToken: token).ResponseAsync;
        }

        async Task VerifyCashCheckoutAsync(Stock.StockClient stock, string warehouse, string product, string priceType)
        {
            var file = Path.GetTempFileName();
            try
            {
                var cache = new StockCache(file);
                var device = new CashFiscalEmulator(file + ".fiscal");
                var cashierOperator = new FiscalOperator(Guid.Parse(cashier.User.Id), cashier.User.Login);
                var shift = await device.OpenShiftAsync(Guid.CreateVersion7(), cashierOperator, token);
                var firstFiscal = await device.GetNextEgaisDocumentAsync(token);
                using var register = await RegisterSession.SignInRegisterAsync(address.AbsoluteUri, cashier.User.Login, cashierPassword, cache, token);
                await register.SyncCatalogAsync(cache, token);
                var date = new DateOnly(2030, 1, 1);
                var unscanned = new SaleBasket(cache, register.Origin, priceType, date, warehouse);
                unscanned.AddProduct(product, 1000);
                unscanned.CheckAgeDocument(register.User, true);
                var postsBefore = fixture.Cheques.Count;
                await RequireCashError(register.SaveEgaisCashSaleAsync(cache, unscanned, warehouse, 15000, device, Connection, token),
                    CashPaymentError.EgaisMissingMarks);
                Require(!cache.HasPendingEgaisSale() && fixture.Cheques.Count == postsBefore, "the cash app rejects a missing mark before talking to UTM");
                var basket = new SaleBasket(cache, register.Origin, priceType, date, warehouse);
                Require((await register.ScanEgaisMarkAsync(basket, UtmEmulator.CashChequeMark, token)).Status == EgaisMarkStatus.Available,
                    "the cash fixture scans a remaining bottle");
                await RequireCashError(register.SaveEgaisCashSaleAsync(cache, basket, warehouse, 15000, device, Connection, token),
                    CashPaymentError.AgeVerificationRequired);
                Require(!cache.HasPendingEgaisSale() && fixture.Cheques.Count == postsBefore, "age check precedes UTM");
                await basket.CheckMaxAgeAsync(register.User, new MaxAgeEmulator(), "TEST:18+", token);
                await RequireCashError(register.SaveEgaisCashSaleAsync(cache, basket, warehouse, 15000, device, Connection, token),
                    CashPaymentError.EgaisRejected);
                Require(!cache.HasPendingEgaisSale() && cache.FindCashReceipt(basket.ReceiptId) is null && await Check(UtmEmulator.CashChequeMark)
                    == EgaisMarkStatus.Available && await device.GetNextEgaisDocumentAsync(token) == firstFiscal,
                    "a UTM rejection clears the intent without payment or fiscal numbering");

                cache.HoldBasket(basket, warehouse, register.User);
                var held = cache.ListHeldBaskets(register.Origin, register.User).Single();
                basket = cache.OpenHeldBasket(register.Origin, register.User, held.Id, held.Revision, date);
                basket.CheckAgeDocument(register.User, true);
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
                var interrupted = register.SaveEgaisCashSaleAsync(cache, basket, warehouse, 20000, device, Connection, cancel.Token);
                try
                {
                    await fixture.CashChequeArrived.Task.WaitAsync(token);
                    cancel.Cancel();
                    await interrupted;
                    throw new InvalidOperationException("The first cash request should end before receiving the signature.");
                }
                catch (Exception problem) when (problem is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
                {
                }
                finally
                {
                    fixture.CashChequeReplyReady.TrySetResult();
                }
                cache = new StockCache(file);
                Require(cache.HasPendingEgaisSale() && cache.FindCashReceipt(basket.ReceiptId) is null,
                    "cash intent and the held snapshot survive losing the reply before recording payment");
                try
                {
                    await cache.CloseCashShiftAsync(shift.Id, cashierOperator, device, token);
                    throw new InvalidOperationException("An unfinished EGAIS checkout must retain the fiscal document slot.");
                }
                catch (FiscalShiftException problem) when (problem.Error == FiscalShiftError.PendingReceipts)
                {
                }

                using var reopened = await RegisterSession.SignInRegisterAsync(address.AbsoluteUri, cashier.User.Login, cashierPassword, cache, token);
                CashReceipt? recovered = null;
                while (recovered is null)
                {
                    try
                    {
                        recovered = await reopened.RecoverEgaisCashSaleAsync(cache, token);
                    }
                    catch (CashPaymentException problem) when (problem.Error == CashPaymentError.EgaisPaymentPending)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(50), token);
                    }
                }
                Require(recovered.Id == basket.ReceiptId && recovered.ChangeKopecks == 5000 && recovered.EgaisSale?.FiscalDocument == firstFiscal
                    && recovered.EgaisSale.Signature == UtmEmulator.ChequeSignature && fixture.Cheques.Count == postsBefore + 2
                    && cache.ListHeldBaskets(reopened.Origin, reopened.User).Count == 0,
                    "a new register session restores the same cash sale and signature without a third UTM submission");
                await reopened.FlushCashSalesAsync(cache, token);
                Require(cache.ReadCashQueue(reopened.Origin, reopened.User.Id).AwaitingFiscalization == 1
                    && await Check(UtmEmulator.CashChequeMark) == EgaisMarkStatus.Reserved,
                    "the server receives no marked stock sale before fiscal confirmation");
                await device.FiscalizeSaleAsync(recovered, token);
                await RequireCashError(reopened.CancelEgaisCashSaleAsync(cache, device, token), CashPaymentError.EgaisCancellationUnavailable);
                Require(fixture.Cheques.Count == postsBefore + 2 && cache.FindFiscalConfirmation(recovered.Id) is null,
                    "the numbered document already issued by the device cannot be reversed even before local confirmation is saved");
                await reopened.FiscalizeCashSalesAsync(cache, device, token);
                await reopened.FlushCashSalesAsync(cache, token);
                var acceptance = cache.FindFiscalConfirmation(recovered.Id);
                Require(acceptance?.DocumentNumber == firstFiscal.DocumentNumber && !cache.HasPendingEgaisSale()
                    && cache.ReadCashQueue(reopened.Origin, reopened.User.Id).Pending == 0
                    && await Check(UtmEmulator.CashChequeMark) == EgaisMarkStatus.Sold,
                    "the fiscal emulator issues the agreed document and cash sync posts its exact mark");
                var again = await reopened.SaveEgaisCashSaleAsync(cache, basket, warehouse, 20000, device, Connection, token);
                await reopened.FiscalizeCashSalesAsync(cache, device, token);
                Require(again.Id == recovered.Id && fixture.Cheques.Count == postsBefore + 2
                    && (await device.GetNextEgaisDocumentAsync(token)).DocumentNumber == firstFiscal.DocumentNumber + 1,
                    "a repeated cash confirmation issues no further fiscal or UTM document");

                var cancelledBasket = new SaleBasket(cache, reopened.Origin, priceType, date, warehouse);
                await reopened.ScanEgaisMarkAsync(cancelledBasket, UtmEmulator.CancelChequeMark, token);
                cache.HoldBasket(cancelledBasket, warehouse, reopened.User);
                var heldForCancellation = cache.ListHeldBaskets(reopened.Origin, reopened.User).Single();
                cancelledBasket = cache.OpenHeldBasket(reopened.Origin, reopened.User, heldForCancellation.Id, heldForCancellation.Revision, date);
                cancelledBasket.CheckAgeDocument(reopened.User, true);
                var toCancel = await reopened.SaveEgaisCashSaleAsync(cache, cancelledBasket, warehouse, 15000, device, Connection, token);
                var next = await device.GetNextEgaisDocumentAsync(token);
                using var stopCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                var cancelling = reopened.CancelEgaisCashSaleAsync(cache, device, stopCancellation.Token);
                try
                {
                    await fixture.CashCancellationArrived.Task.WaitAsync(token);
                    stopCancellation.Cancel();
                    await cancelling;
                    throw new InvalidOperationException("The UTM should receive the virtual return before the register loses the reply.");
                }
                catch (Exception problem) when (problem is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
                {
                }
                finally
                {
                    fixture.CashCancellationReplyReady.TrySetResult();
                }
                cache = new StockCache(file);
                Require(cache.HasPendingEgaisCancellation(), "the register persists the cancellation intent before asking UTM");
                await reopened.FiscalizeCashSalesAsync(cache, device, token);
                await reopened.FlushCashSalesAsync(cache, token);
                Require(cache.FindFiscalConfirmation(toCancel.Id) is null && await device.GetNextEgaisDocumentAsync(token) == next,
                    "fiscalization and server sync skip the cheque while cancellation is pending");
                EgaisSaleCheque? cancelled;
                do
                {
                    cancelled = await reopened.RecoverEgaisCashCancellationAsync(cache, token);
                    if (cancelled?.CancellationStatus == EgaisSaleChequeStatus.Sending)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(50), token);
                    }
                } while (cancelled?.CancellationStatus == EgaisSaleChequeStatus.Sending);
                Require(cancelled is { Status: EgaisSaleChequeStatus.Cancelled, CancellationStatus: EgaisSaleChequeStatus.Signed }
                    && !cache.HasPendingEgaisSale() && !cache.HasPendingEgaisCancellation() && await Check(UtmEmulator.CancelChequeMark) == EgaisMarkStatus.Available
                    && cache.ReadCashQueue(reopened.Origin, reopened.User.Id).Pending == 0 && fixture.Cheques.Count == postsBefore + 4
                    && cache.ListHeldBaskets(reopened.Origin, reopened.User).Count == 0,
                    "a recovered cancellation frees the mark and preserves the cancelled cash record outside the active queue");
                await RequireCashError(reopened.SaveEgaisCashSaleAsync(cache, cancelledBasket, warehouse, 15000, device, Connection, token),
                    CashPaymentError.EgaisCancellationUnavailable);
                XNamespace envelope = "http://fsrar.ru/WEGAIS/WB_DOC_SINGLE_01";
                XNamespace cheque = "http://fsrar.ru/WEGAIS/ChequeV3";
                var original = fixture.Cheques.ElementAt(postsBefore + 2).Element(envelope + "Document")!.Element(envelope + "ChequeV3")!;
                var reversal = fixture.Cheques.ElementAt(postsBefore + 3).Element(envelope + "Document")!.Element(envelope + "ChequeV3")!;
                Require((string?)reversal.Element(cheque + "Header")?.Element(cheque + "Type") == "Возврат"
                    && (int?)reversal.Element(cheque + "Header")?.Element(cheque + "Number") == cancelled!.CancellationDocumentNumber
                    && cancelled.CancellationDocumentNumber != next.DocumentNumber
                    && (string?)original.Element(cheque + "Identity") != (string?)reversal.Element(cheque + "Identity")
                    && XNode.DeepEquals(original.Element(cheque + "Content"), reversal.Element(cheque + "Content")),
                    "the virtual return preserves the original marks and amounts with separate document numbering");

                var uncertain = new SaleBasket(cache, reopened.Origin, priceType, date, warehouse);
                await reopened.ScanEgaisMarkAsync(uncertain, UtmEmulator.UncertainCashChequeMark, token);
                uncertain.CheckAgeDocument(reopened.User, true);
                await RequireCashError(reopened.SaveEgaisCashSaleAsync(cache, uncertain, warehouse, 15000, device, Connection, token),
                    CashPaymentError.EgaisOutcomeUnknown);
                await RequireCashError(reopened.RecoverEgaisCashSaleAsync(new StockCache(file), token), CashPaymentError.EgaisOutcomeUnknown);
                Require(cache.HasPendingEgaisSale() && cache.FindCashReceipt(uncertain.ReceiptId) is null
                    && cache.FindFiscalConfirmation(uncertain.ReceiptId) is null && fixture.Cheques.Count == postsBefore + 5,
                    "an unknown UTM answer retains the intent and keeps subsequent cash and fiscal booking pending");
                var retained = await RetainedReviewAsync(EgaisChequeReviewKind.Sale, uncertain.ReceiptId);
                var reviewer = new Stock.StockClient(admin);
                await ExpectErrorAsync(stock.ListPendingEgaisChequeReviewsAsync(new ListPendingEgaisChequeReviewsRequest(),
                    cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
                await ExpectErrorAsync(stock.ReconcileEgaisChequeAsync(retained, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
                var mismatched = retained.Clone();
                mismatched.DocumentXml = ByteString.CopyFromUtf8(retained.DocumentXml.ToStringUtf8().Replace("150.00", "151.00", StringComparison.Ordinal));
                await ExpectErrorAsync(reviewer.ReconcileEgaisChequeAsync(mismatched, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
                mismatched = retained.Clone();
                mismatched.ReplyXml = ByteString.CopyFromUtf8("<A><error>Подписание предыдущего чека не завершено</error></A>");
                await ExpectErrorAsync(reviewer.ReconcileEgaisChequeAsync(mismatched, cancellationToken: token).ResponseAsync, StatusCode.InvalidArgument);
                mismatched.ReplyXml = ByteString.CopyFromUtf8(retained.ReplyXml.ToStringUtf8().Replace("cn=030000100001", "cn=030000100002", StringComparison.Ordinal));
                await ExpectErrorAsync(reviewer.ReconcileEgaisChequeAsync(mismatched, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
                Require(await Check(UtmEmulator.UncertainCashChequeMark) == EgaisMarkStatus.Reserved,
                    "unrelated and inconclusive evidence leaves the sale reserved");
                var reviewed = await Task.WhenAll(
                    reviewer.ReconcileEgaisChequeAsync(retained, cancellationToken: token).ResponseAsync,
                    reviewer.ReconcileEgaisChequeAsync(retained, cancellationToken: token).ResponseAsync);
                Require(reviewed[0].Equals(reviewed[1]) && reviewed[0] is { Status: EgaisSaleChequeStatus.Signed, ReviewedBy.Length: > 0 }
                    && reviewed[0].ReviewedAtUnixSeconds > 0, "one review saves the recovered signature and concurrent replay returns the same audit details");
                var altered = retained.Clone();
                altered.EvidenceNote += " Changed after review.";
                await ExpectErrorAsync(reviewer.ReconcileEgaisChequeAsync(altered, cancellationToken: token).ResponseAsync, StatusCode.AlreadyExists);
                var restoredCache = new StockCache(file);
                var reviewedSale = await reopened.RecoverEgaisCashSaleAsync(restoredCache, token);
                await reopened.FiscalizeCashSalesAsync(restoredCache, device, token);
                await reopened.FlushCashSalesAsync(restoredCache, token);
                Require(reviewedSale?.Id == uncertain.ReceiptId && reviewedSale.EgaisSale?.Signature == UtmEmulator.ChequeSignature
                    && await Check(UtmEmulator.UncertainCashChequeMark) == EgaisMarkStatus.Sold && fixture.Cheques.Count == postsBefore + 5,
                    "a retained signature lets the original register resume its sale without another UTM call");
                Console.WriteLine("EGAIS cash checkout passed: rejected marks, lost register reply, resumed payment, fiscal confirmation, stock sync and unknown UTM outcome.");
                Console.WriteLine("EGAIS cancellation passed: local fiscal proof, virtual receipt, lost reply, register recovery and mark release.");
            }
            finally
            {
                foreach (var suffix in new[] { "", "-wal", "-shm", ".fiscal", ".fiscal-wal", ".fiscal-shm" })
                {
                    File.Delete(file + suffix);
                }
            }

            async Task<EgaisMarkStatus> Check(string code) =>
                (await stock.CheckEgaisMarksAsync(new CheckEgaisMarksRequest
                {
                    WarehouseId = warehouse, Marks = { new EgaisMarkScan { Code = code } }
                }, cancellationToken: token)).Marks.Single().Status;
        }

        async Task VerifyCardCheckoutAsync(Stock.StockClient stock, string warehouse, string priceType)
        {
            var file = Path.GetTempFileName();
            try
            {
                var cache = new StockCache(file);
                var device = new CashFiscalEmulator(file + ".fiscal");
                var terminal = new CardTerminalEmulator(file + ".terminal");
                var fiscalOperator = new FiscalOperator(Guid.Parse(cashier.User.Id), cashier.User.Login);
                await device.OpenShiftAsync(Guid.CreateVersion7(), fiscalOperator, token);
                var first = await device.GetNextEgaisDocumentAsync(token);
                using var register = await RegisterSession.SignInRegisterAsync(address.AbsoluteUri, cashier.User.Login, cashierPassword, cache, token);
                await register.SyncCatalogAsync(cache, token);
                var basket = await Scan(register, cache, UtmEmulator.CardChequeMark);
                var postsBefore = fixture.Cheques.Count;
                await RequireCashError(register.PayEgaisByCardAsync(cache, basket, warehouse, device, terminal, Connection, token),
                    CashPaymentError.EgaisRejected);
                Require(!File.Exists(file + ".terminal") && !cache.HasPendingEgaisSale() && fixture.Cheques.Count == postsBefore + 1,
                    "the card terminal remains untouched when UTM rejects a cheque");

                var declineTerminal = new CardTerminalEmulator(file + ".declined", declinePayments: true);
                var decline = await register.PayEgaisByCardAsync(cache, basket, warehouse, device, declineTerminal, Connection, token);
                Require(decline is { Status: CardPaymentStatus.Declined, Receipt: null } && !cache.HasPendingEgaisSale()
                    && await Check(UtmEmulator.CardChequeMark) == EgaisMarkStatus.Available
                    && fixture.Cheques.Count == postsBefore + 3 && await device.GetNextEgaisDocumentAsync(token) == first,
                    "terminal decline sends a virtual return, releases the mark and preserves the fiscal document slot");

                var approvedBasket = await Scan(register, cache, UtmEmulator.CardChequeMark);
                var interrupted = new CashSaleScenario.InterruptedTerminal(terminal, commitPayment: true);
                await LostTerminalReply(register.PayEgaisByCardAsync(cache, approvedBasket, warehouse, device, interrupted, Connection, token));
                cache = new StockCache(file);
                using var reopened = await RegisterSession.SignInRegisterAsync(address.AbsoluteUri, cashier.User.Login, cashierPassword, cache, token);
                var pending = cache.FindPendingEgaisCardSale(reopened.Origin, reopened.User.Id);
                Require(pending?.Id == approvedBasket.ReceiptId && pending.EgaisSale?.Signature == UtmEmulator.ChequeSignature
                    && cache.FindCashReceipt(approvedBasket.ReceiptId) is null && interrupted.PayCalls == 1
                    && await reopened.RecoverEgaisCashSaleAsync(cache, token) is null,
                    "the register persists the signed operation and keeps an interrupted card payment out of the cash queue");
                await RequireCashError(reopened.CancelEgaisCashSaleAsync(cache, device, token), CashPaymentError.EgaisCancellationUnavailable);
                var recovered = await reopened.RecoverEgaisCardSaleAsync(cache, device, interrupted, EgaisCardAction.Cancel, token);
                Require(recovered is { Status: CardPaymentStatus.Approved, Receipt: { } }
                    && recovered.Receipt.Id == approvedBasket.ReceiptId && recovered.Receipt.TerminalOperationId == pending!.TerminalOperationId
                    && recovered.Receipt.CardTotalKopecks == 15000 && recovered.Receipt.CashTotalKopecks == 0
                    && fixture.Cheques.Count == postsBefore + 4 && interrupted.PayCalls == 1,
                    "a cancellation request recovers an already approved terminal payment without a second charge or a virtual return");
                await reopened.FlushCashSalesAsync(cache, token);
                Require(await Check(UtmEmulator.CardChequeMark) == EgaisMarkStatus.Reserved,
                    "the marked card sale waits for fiscal confirmation before posting stock");
                await reopened.FiscalizeCashSalesAsync(cache, device, token);
                await reopened.FlushCashSalesAsync(cache, token);
                var same = await reopened.PayEgaisByCardAsync(cache, approvedBasket, warehouse, device, interrupted, Connection, token);
                Require(same.Receipt?.Id == approvedBasket.ReceiptId && interrupted.PayCalls == 1
                    && cache.FindFiscalConfirmation(approvedBasket.ReceiptId)?.DocumentNumber == first.DocumentNumber
                    && await Check(UtmEmulator.CardChequeMark) == EgaisMarkStatus.Sold,
                    "the approved card sale posts once from its scheduled fiscal document");

                var cancelledBasket = await Scan(reopened, cache, UtmEmulator.CardCancelledChequeMark);
                var beforeTerminal = new CashSaleScenario.InterruptedTerminal(terminal, commitPayment: false);
                await LostTerminalReply(reopened.PayEgaisByCardAsync(cache, cancelledBasket, warehouse, device, beforeTerminal, Connection, token));
                Require(await reopened.RecoverEgaisCardSaleAsync(cache, device, beforeTerminal, EgaisCardAction.Check, token) is null
                    && beforeTerminal.PayCalls == 1 && cache.HasPendingEgaisSale(),
                    "automatic recovery checks an interrupted terminal connection without initiating payment");
                var cancelled = await reopened.RecoverEgaisCardSaleAsync(cache, device, beforeTerminal, EgaisCardAction.Cancel, token);
                Require(cancelled is { Status: CardPaymentStatus.Cancelled, Receipt: null } && !cache.HasPendingEgaisSale()
                    && fixture.Cheques.Count == postsBefore + 6
                    && await Check(UtmEmulator.CardCancelledChequeMark) == EgaisMarkStatus.Available
                    && cache.FindFiscalConfirmation(cancelledBasket.ReceiptId) is null,
                    "the terminal cancels the unsent operation before UTM releases the mark");
                Console.WriteLine("EGAIS card checkout passed: UTM rejection, terminal decline, lost approval, recovery, fiscal posting and explicit cancellation.");

                var resold = await Scan(reopened, cache, UtmEmulator.CardCancelledChequeMark);
                var sold = (await reopened.PayEgaisByCardAsync(cache, resold, warehouse, device, terminal, Connection, token)).Receipt!;
                await reopened.FiscalizeCashSalesAsync(cache, device, token);
                await reopened.FlushCashSalesAsync(cache, token);
                var draft = await reopened.PrepareEgaisReturnAsync(cache, Guid.CreateVersion7(), sold.Id,
                    [new CashReturnQuantity(sold.Lines.Single().Product.Id, 1000, [UtmEmulator.CardCancelledChequeMark])], device, token);
                var manager = new Stock.StockClient(BenchmarkAccess.Authorized(channel, await EmployeeAsync("manager")));
                var approval = await manager.ApproveRegisterReturnAsync(StockCache.ReturnApprovalRequest(draft), cancellationToken: token);
                var unused = new CashSaleScenario.InterruptedTerminal(terminal, commitPayment: false);
                var unknown = await reopened.SaveEgaisReturnAsync(cache, draft, approval, device, unused, token);
                cache = new StockCache(file);
                var retry = await reopened.RecoverEgaisReturnAsync(cache, device, unused, submitTerminal: true, token, draft.Id);
                Require(unknown is { Status: EgaisSaleChequeStatus.Unknown, Receipt: null }
                    && unknown == retry && cache.FindPendingEgaisReturn(reopened.Origin, reopened.User.Id)?.Id == draft.Id
                    && unused.PayCalls == 0 && fixture.Cheques.Count == postsBefore + 8
                    && await Check(UtmEmulator.CardCancelledChequeMark) == EgaisMarkStatus.Sold,
                    "an uncertain UTМ return stays pending across restart without a new UTM submission or bank refund");
                await reopened.FiscalizeCashSalesAsync(cache, device, token);
                Require(cache.FindFiscalConfirmation(draft.Id) is null && cache.HasPendingEgaisReturn(),
                    "an uncertain UTM return never enters the fiscal queue");
                var retained = await RetainedReviewAsync(EgaisChequeReviewKind.Return, draft.Id);
                var reviewer = new Stock.StockClient(admin);
                var reused = retained.Clone();
                reused.ReplyXml = ByteString.CopyFromUtf8(
                    $"<A><url>{UtmEmulator.ChequeUrl}</url><sign>{UtmEmulator.ChequeSignature}</sign><ver>2</ver></A>");
                await ExpectErrorAsync(reviewer.ReconcileEgaisChequeAsync(reused, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
                var confirmed = await reviewer.ReconcileEgaisChequeAsync(retained, cancellationToken: token);
                Require(confirmed.Status == EgaisSaleChequeStatus.Signed && await Check(UtmEmulator.CardCancelledChequeMark) == EgaisMarkStatus.Sold,
                    "a reviewed return receives a signature while the original stock remains sold");
                var ready = await reopened.RecoverEgaisReturnAsync(cache, device, terminal, submitTerminal: true, token, draft.Id);
                await reopened.FiscalizeCashSalesAsync(cache, device, token);
                await reopened.FlushCashSalesAsync(cache, token);
                Require(ready is { TerminalStatus: CardPaymentStatus.Approved, Receipt.OriginalReceiptId: var original }
                    && original == sold.Id && fixture.Cheques.Count == postsBefore + 8
                    && await Check(UtmEmulator.CardCancelledChequeMark) == EgaisMarkStatus.Available,
                    "the original marked return resumes payment and fiscalization without a repeated request to UTM");
            }
            finally
            {
                foreach (var suffix in new[] { "", "-wal", "-shm", ".fiscal", ".fiscal-wal", ".fiscal-shm", ".declined", ".terminal" })
                {
                    File.Delete(file + suffix);
                }
            }

            async Task<SaleBasket> Scan(RegisterSession register, StockCache cache, string code)
            {
                var basket = new SaleBasket(cache, register.Origin, priceType, new DateOnly(2030, 1, 1), warehouse);
                Require((await register.ScanEgaisMarkAsync(basket, code, token)).Status == EgaisMarkStatus.Available,
                    "the card fixture scans a remaining bottle");
                basket.CheckAgeDocument(register.User, true);
                return basket;
            }

            async Task<EgaisMarkStatus> Check(string code) =>
                (await stock.CheckEgaisMarksAsync(new CheckEgaisMarksRequest
                {
                    WarehouseId = warehouse, Marks = { new EgaisMarkScan { Code = code } }
                }, cancellationToken: token)).Marks.Single().Status;

            static async Task LostTerminalReply(Task payment)
            {
                try
                {
                    await payment;
                }
                catch (IOException)
                {
                    return;
                }
                throw new InvalidOperationException("The terminal connection should have interrupted the first payment.");
            }
        }

        async Task VerifyCardRefundAsync(Stock.StockClient stock, string warehouse, string product, string priceType)
        {
            var file = Path.GetTempFileName();
            try
            {
                var cache = new StockCache(file);
                var terminal = new CardTerminalEmulator(file + ".terminal");
                var device = new CashFiscalEmulator(file + ".fiscal");
                var fiscalOperator = new FiscalOperator(Guid.Parse(cashier.User.Id), cashier.User.Login);
                var shift = await device.OpenShiftAsync(Guid.CreateVersion7(), fiscalOperator, token);
                var expectedSlot = await device.GetNextEgaisDocumentAsync(token);
                using var register = await RegisterSession.SignInRegisterAsync(address.AbsoluteUri, cashier.User.Login, cashierPassword, cache, token);
                await register.SyncCatalogAsync(cache, token);
                var balance = await ReadBalance();
                var postsBefore = fixture.Cheques.Count;
                var paid = await Pay(register, UtmEmulator.CardRefundChequeMark);
                var failedDevice = new InterruptedFiscalDevice(device, issueDocument: false);
                await LostReply(register.FiscalizeCashSalesAsync(cache, failedDevice, token));
                Require(cache.FindFiscalConfirmation(paid.Id) is null && await device.GetNextEgaisDocumentAsync(token) == expectedSlot
                    && cache.FindUnfiscalizedEgaisCardSale(register.Origin, register.User.Id)?.Id == paid.Id,
                    "the paid checkout is eligible for a refund after a failure before fiscal issuance");

                var declining = new CardTerminalEmulator(file + ".terminal", declinePayments: true);
                var declined = await register.RefundUnfiscalizedEgaisCardSaleAsync(cache, paid.Id, failedDevice, declining, token);
                Require(declined is { TerminalStatus: CardPaymentStatus.Declined, Cheque: null }
                    && await MarkStatus(UtmEmulator.CardRefundChequeMark) == EgaisMarkStatus.Reserved
                    && fixture.Cheques.Count == postsBefore + 1,
                    "declined refund keeps the mark reserved and does not send a virtual return");
                Require(await register.RecoverEgaisCashCancellationAsync(cache, token) is null,
                    "ordinary EGAIS cancellation recovery waits for the terminal refund");
                await register.FiscalizeCashSalesAsync(cache, device, token);
                await register.FlushCashSalesAsync(cache, token);
                Require(cache.HasPendingEgaisSale() && cache.FindFiscalConfirmation(paid.Id) is null && await ReadBalance() == balance,
                    "during refund recovery the original sale stays out of both fiscal and stock queues");

                var interrupted = new CashSaleScenario.InterruptedTerminal(terminal, commitPayment: true);
                await LostReply(register.RefundUnfiscalizedEgaisCardSaleAsync(cache, paid.Id, device, interrupted, token));
                var request = interrupted.Request!;
                Require(request.OriginalOperationId == paid.TerminalOperationId && request.AmountKopecks == paid.CardTotalKopecks
                    && fixture.Cheques.Count == postsBefore + 1,
                    "the terminal refund references the approved charge and UTM waits for its result");
                cache = new StockCache(file);
                using var reopened = await RegisterSession.SignInRegisterAsync(address.AbsoluteUri, cashier.User.Login, cashierPassword, cache, token);
                var recovered = await reopened.RecoverEgaisCardRefundAsync(cache, device, interrupted, token);
                Require(recovered is { TerminalStatus: CardPaymentStatus.Approved, Cheque.Status: EgaisSaleChequeStatus.Cancelled }
                    && interrupted.PayCalls == 1 && fixture.Cheques.Count == postsBefore + 2
                    && await MarkStatus(UtmEmulator.CardRefundChequeMark) == EgaisMarkStatus.Available
                    && !cache.HasPendingEgaisSale() && await ReadBalance() == balance
                    && await device.GetNextEgaisDocumentAsync(token) == expectedSlot,
                    "a new register session finds the original approved refund and cancels EGAIS without a fiscal or stock movement");
                var replay = await reopened.RefundUnfiscalizedEgaisCardSaleAsync(cache, paid.Id, device, interrupted, token);
                Require(replay?.Cheque?.CancellationDocumentNumber == recovered?.Cheque?.CancellationDocumentNumber
                    && interrupted.PayCalls == 1 && fixture.Cheques.Count == postsBefore + 2,
                    "repeating the completed refund performs neither a new terminal operation nor a second UTM cancellation");

                var issued = await Pay(reopened, UtmEmulator.CardRefundChequeMark);
                await LostReply(reopened.FiscalizeCashSalesAsync(cache, new InterruptedFiscalDevice(device, issueDocument: true), token));
                Require(cache.FindFiscalConfirmation(issued.Id) is null, "the register has not received the fiscal confirmation");
                await RequireCashError(reopened.RefundUnfiscalizedEgaisCardSaleAsync(cache, issued.Id, device, interrupted, token),
                    CashPaymentError.EgaisCancellationUnavailable);
                Require(interrupted.PayCalls == 1 && fixture.Cheques.Count == postsBefore + 3,
                    "a document already issued by the device prevents a refund even after a lost fiscal reply");
                await reopened.FiscalizeCashSalesAsync(cache, device, token);
                await reopened.FlushCashSalesAsync(cache, token);
                Require(await MarkStatus(UtmEmulator.CardRefundChequeMark) == EgaisMarkStatus.Sold && await ReadBalance() == balance - 1000,
                    "the already issued sale recovers normally after the refund attempt");

                var returnSlot = await device.GetNextEgaisDocumentAsync(token);
                var returnDraft = await reopened.PrepareEgaisReturnAsync(cache, Guid.CreateVersion7(), issued.Id,
                    [new CashReturnQuantity(product, 1000, [UtmEmulator.CardRefundChequeMark])], device, token);
                var manager = new Stock.StockClient(BenchmarkAccess.Authorized(channel, await EmployeeAsync("manager")));
                var approval = await manager.ApproveRegisterReturnAsync(StockCache.ReturnApprovalRequest(returnDraft), cancellationToken: token);
                var refusedReturn = await reopened.SaveEgaisReturnAsync(cache, returnDraft, approval, device, declining, token);
                Require(refusedReturn is { Status: EgaisSaleChequeStatus.Signed, TerminalStatus: CardPaymentStatus.Declined, Receipt: null }
                    && cache.FindPendingEgaisReturn(reopened.Origin, reopened.User.Id)?.Id == returnDraft.Id
                    && await MarkStatus(UtmEmulator.CardRefundChequeMark) == EgaisMarkStatus.Sold,
                    "a declined terminal reply preserves the approved marked return and does not restore stock");
                await RequireShiftError(cache.CloseCashShiftAsync(shift.Id, fiscalOperator, device, token));
                var lostActualRefund = new CashSaleScenario.InterruptedTerminal(terminal, commitPayment: true);
                await LostReply(reopened.RecoverEgaisReturnAsync(cache, device, lostActualRefund, submitTerminal: true, token, returnDraft.Id));
                var bankAttempt = lostActualRefund.Request!;
                Require(bankAttempt.OperationId != returnDraft.Id && bankAttempt.OriginalOperationId == issued.TerminalOperationId,
                    "a definite terminal refusal allows a new bank attempt tied to the same original charge and approved return");
                cache = new StockCache(file);
                using var afterReturnRestart = await RegisterSession.SignInRegisterAsync(address.AbsoluteUri, cashier.User.Login, cashierPassword, cache, token);
                var registeredReturn = await afterReturnRestart.RecoverEgaisReturnAsync(cache, device, lostActualRefund,
                    submitTerminal: false, token, returnDraft.Id);
                Require(registeredReturn is { TerminalStatus: CardPaymentStatus.Approved, Receipt: not null }
                    && registeredReturn.Receipt.EgaisTerminalOperationId == bankAttempt.OperationId
                    && lostActualRefund.PayCalls == 1 && cache.FindFiscalConfirmation(returnDraft.Id) is null,
                    "the same successful bank attempt is recovered from the terminal after restarting the register");
                await afterReturnRestart.FlushCashSalesAsync(cache, token);
                Require(await ReadBalance() == balance - 1000, "the terminal refund alone does not restore stock");
                await LostReply(afterReturnRestart.FiscalizeCashSalesAsync(cache, new InterruptedFiscalDevice(device, issueDocument: true), token));
                await afterReturnRestart.FiscalizeCashSalesAsync(cache, device, token);
                await afterReturnRestart.FlushCashSalesAsync(cache, token);
                Require(cache.FindFiscalConfirmation(returnDraft.Id)?.DocumentNumber == returnSlot.DocumentNumber
                    && cache.ReadCashQueue(afterReturnRestart.Origin, afterReturnRestart.User.Id).Pending == 0
                    && !cache.HasPendingEgaisReturn() && cache.FindPendingRefundPayout(afterReturnRestart.Origin, afterReturnRestart.User.Id) is null
                    && await ReadBalance() == balance && await MarkStatus(UtmEmulator.CardRefundChequeMark) == EgaisMarkStatus.Available
                    && fixture.Cheques.Count == postsBefore + 4,
                    "the card return recovers the fiscal reply, posts once and frees the mark without requesting a cash payout");
                var repeatedReturn = await afterReturnRestart.RecoverEgaisReturnAsync(cache, device, lostActualRefund, submitTerminal: true, token, returnDraft.Id);
                Require(repeatedReturn?.Receipt?.Id == returnDraft.Id && lostActualRefund.PayCalls == 1 && fixture.Cheques.Count == postsBefore + 4,
                    "a completed marked return is replayed without a new card refund or UTM request");

                var uncertain = await Pay(reopened, UtmEmulator.UncertainCardRefundChequeMark);
                var reverted = await reopened.RefundUnfiscalizedEgaisCardSaleAsync(cache, uncertain.Id, device, terminal, token);
                var queried = await reopened.RecoverEgaisCardRefundAsync(new StockCache(file), device, interrupted, token);
                Require(reverted is { TerminalStatus: CardPaymentStatus.Approved, Cheque.CancellationStatus: EgaisSaleChequeStatus.Unknown }
                    && queried?.Cheque?.CancellationDocumentNumber == reverted.Cheque.CancellationDocumentNumber && interrupted.PayCalls == 1
                    && fixture.Cheques.Count == postsBefore + 6 && cache.HasPendingEgaisSale()
                    && await MarkStatus(UtmEmulator.UncertainCardRefundChequeMark) == EgaisMarkStatus.Reserved
                    && await ReadBalance() == balance,
                    "an uncertain UTM cancellation keeps the mark reserved and fetches the same outcome without another refund");
                await reopened.FiscalizeCashSalesAsync(cache, device, token);
                Require(cache.FindFiscalConfirmation(uncertain.Id) is null, "an ambiguous cancellation stays out of the fiscal queue");
                await RequireShiftError(cache.CloseCashShiftAsync(shift.Id, fiscalOperator, device, token));
                var retained = await RetainedReviewAsync(EgaisChequeReviewKind.Cancellation, uncertain.Id);
                var reviewer = new Stock.StockClient(admin);
                var resolved = await reviewer.ReconcileEgaisChequeAsync(retained, cancellationToken: token);
                var final = await reopened.RecoverEgaisCardRefundAsync(cache, device, interrupted, token);
                Require(resolved is { Status: EgaisSaleChequeStatus.Signed, DocumentNumber: >= 2_000_000_000 }
                    && final is { TerminalStatus: CardPaymentStatus.Approved, Cheque.Status: EgaisSaleChequeStatus.Cancelled }
                    && interrupted.PayCalls == 1 && await MarkStatus(UtmEmulator.UncertainCardRefundChequeMark) == EgaisMarkStatus.Available
                    && !cache.HasPendingEgaisSale() && fixture.Cheques.Count == postsBefore + 6,
                    "a retained virtual cancellation signature releases the held mark without another card refund or fiscal document");
                Console.WriteLine("EGAIS card refund passed: failure before issuance, declined and lost terminal replies, lost fiscal reply and unknown UTM cancellation.");
                Console.WriteLine("Register EGAIS card return passed: manager approval, terminal refusal and retry, restart, fiscal replay and stock posting.");

                async Task<CashReceipt> Pay(RegisterSession session, string code)
                {
                    var basket = new SaleBasket(cache, session.Origin, priceType, new DateOnly(2030, 1, 1), warehouse);
                    Require((await session.ScanEgaisMarkAsync(basket, code, token)).Status == EgaisMarkStatus.Available, "scan a card refund fixture mark");
                    basket.CheckAgeDocument(session.User, true);
                    var paid = await session.PayEgaisByCardAsync(cache, basket, warehouse, device, terminal, Connection, token);
                    Require(paid is { Status: CardPaymentStatus.Approved, Receipt: not null }, "the card payment is approved");
                    return paid.Receipt!;
                }

                async Task<EgaisMarkStatus> MarkStatus(string code) =>
                    (await stock.CheckEgaisMarksAsync(new CheckEgaisMarksRequest
                    {
                        WarehouseId = warehouse, Marks = { new EgaisMarkScan { Code = code } }
                    }, cancellationToken: token)).Marks.Single().Status;

                async Task<long> ReadBalance() =>
                    (await stock.GetBalanceAsync(new GetBalanceRequest { WarehouseId = warehouse, ProductId = product }, cancellationToken: token))
                    .QuantityMilli;
            }
            finally
            {
                foreach (var suffix in new[] { "", "-wal", "-shm", ".terminal", ".terminal-wal", ".terminal-shm", ".fiscal", ".fiscal-wal", ".fiscal-shm" })
                {
                    File.Delete(file + suffix);
                }
            }

            static async Task LostReply(Task operation)
            {
                try
                {
                    await operation;
                }
                catch (IOException)
                {
                    return;
                }
                throw new InvalidOperationException("The device connection should have interrupted the operation.");
            }

            static async Task RequireShiftError(Task closing)
            {
                try
                {
                    await closing;
                }
                catch (FiscalShiftException problem) when (problem.Error == FiscalShiftError.PendingReceipts)
                {
                    return;
                }
                throw new InvalidOperationException("The unresolved refund must keep the shift open.");
            }
        }

        async Task VerifyBonusCheckoutAsync(Stock.StockClient stock, Stock.StockClient cashierStock, Commercial.CommercialClient commercial,
            string warehouse, string bottle, string volume, string priceType)
        {
            var file = Path.GetTempFileName();
            try
            {
                var loyalty = new Loyalty.LoyaltyClient(admin);
                var bread = new AddReferenceRequest
                {
                    Id = NewId(), Name = "Fixture bread", SourceSystem = "egais_fixture", SourceId = NewId()
                };
                var buyer = new AddCounterpartyRequest
                {
                    Id = NewId(), Name = "Fixture bonus buyer", SourceSystem = "egais_fixture", SourceId = NewId(), Customer = true
                };
                var vat = new VatRate
                {
                    Id = NewId(), Code = "egais-bread-" + NewId(), Name = "Fixture bread VAT", SourceSystem = "egais_fixture",
                    SourceId = NewId(), Treatment = VatTreatment.Rate, RateBasisPoints = 2000, EffectiveFrom = Date
                };
                var cardCode = "EG-" + Guid.NewGuid().ToString("N");
                await stock.AddProductAsync(bread, cancellationToken: token);
                await stock.PostReceiptAsync(new PostReceiptRequest
                {
                    DocumentId = NewId(), WarehouseId = warehouse,
                    Lines = { new ReceiptLine { ProductId = bread.Id, QuantityMilli = 10000, UnitCostKopecks = 1000 } }
                }, cancellationToken: token);
                await commercial.AddVatRateAsync(vat, cancellationToken: token);
                await commercial.SetProductPriceAsync(new ProductPrice
                {
                    Id = NewId(), ProductId = bread.Id, PriceTypeId = priceType, SourceSystem = "egais_fixture", SourceId = NewId(),
                    VatCode = vat.Code, AmountKopecks = 5000, IncludesVat = true, EffectiveFrom = Date
                }, cancellationToken: token);
                await commercial.AddCounterpartyAsync(buyer, cancellationToken: token);
                await loyalty.SetBonusProgramAsync(new BonusProgram { Id = NewId(), AccrualBasisPoints = 2500 }, cancellationToken: token);
                await loyalty.EnrollBonusCardAsync(new EnrollBonusCardRequest
                {
                    Id = NewId(), CustomerId = buyer.Id, Code = cardCode
                }, cancellationToken: token);
                Require((await cashierStock.GetProductAsync(new GetProductRequest { ProductId = volume }, cancellationToken: token))
                    is { EgaisAlcohol: true, RequiresEgaisMark: false }, "an unpacked EGAIS receipt classifies the product as alcohol without requiring individual marks");

                var cache = new StockCache(file);
                using var register = await RegisterSession.SignInRegisterAsync(address.AbsoluteUri, cashier.User.Login, cashierPassword, cache, token);
                await register.SyncCatalogAsync(cache, token);
                var device = new CashFiscalEmulator(file + ".fiscal");
                await device.OpenShiftAsync(Guid.CreateVersion7(), new FiscalOperator(Guid.Parse(cashier.User.Id), cashier.User.Login), token);
                var seed = NewBasket();
                seed.AddProduct(bread.Id, 2000);
                seed.SetBonusCard(await ReadCard());
                await register.SaveCashSaleAsync(cache, seed, warehouse, 10000, device, token);
                await register.FiscalizeCashSalesAsync(cache, device, token);
                await register.FlushCashSalesAsync(cache, token);
                Require((await ReadCard()).AvailableKopecks == 2500, "an ordinary purchase earns bonuses for the mixed checkout");
                var nextFiscal = await device.GetNextEgaisDocumentAsync(token);
                var postsBefore = fixture.Cheques.Count;

                var basket = await MixedBasket(UtmEmulator.BonusChequeMark);
                Require(basket.MaximumBonusPaymentKopecks == 5000, "only bread contributes to the cash register's bonus limit");
                await RequireCashError(Pay(basket, 5001), CashPaymentError.InvalidBonusPayment);
                await RequireCashError(Pay(basket, 2501), CashPaymentError.InsufficientBonusBalance);
                Require(fixture.Cheques.Count == postsBefore && !cache.HasPendingEgaisSale()
                    && await MarkStatus(UtmEmulator.BonusChequeMark) == EgaisMarkStatus.Available,
                    "invalid bonus payments leave no checkout, no mark reservation and no cheque to UTM");
                await RequireCashError(Pay(basket, 2000), CashPaymentError.EgaisRejected);
                Require((await ReadCard()) is { AvailableKopecks: 2500, BalanceKopecks: 2500 }
                    && await MarkStatus(UtmEmulator.BonusChequeMark) == EgaisMarkStatus.Available,
                    "UTM rejection releases both the redeemed bonuses and the selected mark");

                var pending = await Pay(basket, 2000);
                Require(pending.CashTotalKopecks == 18000 && pending.ChangeKopecks == 1000
                    && pending.Lines.Single(line => line.Product.Id == bread.Id).BonusPaymentKopecks == 2000
                    && pending.Lines.Single(line => line.Product.Id == bottle).BonusPaymentKopecks == 0
                    && (await ReadCard()) is { AvailableKopecks: 500, BalanceKopecks: 2500 }
                    && await MarkStatus(UtmEmulator.BonusChequeMark) == EgaisMarkStatus.Reserved,
                    "a signed checkout reserves bonuses and keeps the bottle at its quoted price");
                var cashierLoyalty = new Loyalty.LoyaltyClient(BenchmarkAccess.Authorized(channel, cashier));
                await ExpectErrorAsync(cashierLoyalty.ReleaseBonusPaymentAsync(new ReleaseBonusPaymentRequest
                {
                    ReservationId = pending.BonusReservationId!.Value.ToString(), ReceiptId = pending.Id.ToString(),
                    RegisterId = pending.RegisterId.ToString(), CacheEpoch = pending.CatalogEpoch
                }, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
                Require((await register.CancelEgaisCashSaleAsync(cache, device, token)).Status == EgaisSaleChequeStatus.Cancelled
                    && (await ReadCard()).AvailableKopecks == 2500 && await MarkStatus(UtmEmulator.BonusChequeMark) == EgaisMarkStatus.Available
                    && await device.GetNextEgaisDocumentAsync(token) == nextFiscal,
                    "confirmed virtual cancellation releases both holds without issuing a fiscal document");

                await RejectForgedAllocation(pending.ToSaleRequest());
                var completedBasket = await MixedBasket(UtmEmulator.BonusChequeMark);
                var completed = await Pay(completedBasket, 2000);
                await register.FiscalizeCashSalesAsync(cache, device, token);
                await register.FlushCashSalesAsync(cache, token);
                Require((await ReadCard()) is { AvailableKopecks: 5000, BalanceKopecks: 5000 }
                    && await MarkStatus(UtmEmulator.BonusChequeMark) == EgaisMarkStatus.Sold
                    && cache.FindFiscalConfirmation(completed.Id)?.DocumentNumber == nextFiscal.DocumentNumber,
                    "fiscal confirmation posts the marked sale, bonus debit and accrual together");
                var balance = await stock.GetBalanceAsync(new GetBalanceRequest { WarehouseId = warehouse, ProductId = bread.Id }, cancellationToken: token);
                XNamespace chequeNamespace = "http://fsrar.ru/WEGAIS/ChequeV3";
                var xmlPrices = fixture.Cheques.Skip(postsBefore).SelectMany(cheque => cheque.Descendants(chequeNamespace + "Bottle")
                    .Select(entry => (string?)entry.Element(chequeNamespace + "Price")));
                Require(balance.QuantityMilli == 7000 && (await Pay(completedBasket, 2000)).Id == completed.Id
                    && fixture.Cheques.Count == postsBefore + 4 && xmlPrices.SequenceEqual(Enumerable.Repeat("150.00", 4)),
                    "stock posts once and all EGAIS cheques keep the original bottle price");

                var returnSlot = await device.GetNextEgaisDocumentAsync(token);
                var returnReceipt = await register.PrepareEgaisReturnAsync(cache, Guid.CreateVersion7(), completed.Id,
                    [new CashReturnQuantity(bottle, 1000, [UtmEmulator.BonusChequeMark])], device, token);
                var approval = StockCache.ReturnApprovalRequest(returnReceipt);
                var manager = new Stock.StockClient(BenchmarkAccess.Authorized(channel, await EmployeeAsync("manager")));
                var forged = approval.Clone();
                forged.Receipt.BonusPaymentKopecks = 1;
                await ExpectErrorAsync(manager.ApproveRegisterReturnAsync(forged, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
                var approvedReturn = await manager.ApproveRegisterReturnAsync(approval, cancellationToken: token);
                var terminal = new CashSaleScenario.InterruptedTerminal(new CardTerminalEmulator(file + ".terminal"), commitPayment: false);
                var signedReturn = await register.SaveEgaisReturnAsync(cache, returnReceipt, approvedReturn, device, terminal, token);
                Require(signedReturn is { Status: EgaisSaleChequeStatus.Signed, Receipt.CashTotalKopecks: 15000, Receipt.BonusPaymentKopecks: 0 }
                    && cache.FindPendingRefundPayout(register.Origin, register.User.Id) is null && terminal.PayCalls == 0
                    && await MarkStatus(UtmEmulator.BonusChequeMark) == EgaisMarkStatus.Sold,
                    "a cash return is saved after UTM approval without a terminal transaction, stock posting or early payout");
                cache = new StockCache(file);
                using var reopened = await RegisterSession.SignInRegisterAsync(address.AbsoluteUri, cashier.User.Login, cashierPassword, cache, token);
                var recovered = await reopened.RecoverEgaisReturnAsync(cache, device, terminal, submitTerminal: false, token, returnReceipt.Id);
                Require(recovered?.Receipt?.Id == returnReceipt.Id && fixture.Cheques.Count == postsBefore + 5,
                    "a pending cash return is restored after reopening the register without resending the XML");
                await reopened.FiscalizeCashSalesAsync(cache, device, token);
                Require(cache.FindPendingRefundPayout(reopened.Origin, reopened.User.Id)?.Id == returnReceipt.Id,
                    "cash payout appears after fiscal confirmation");
                cache.ConfirmRefundPayout(returnReceipt.Id, reopened.Origin, reopened.User.Id);
                cache.ConfirmRefundPayout(returnReceipt.Id, reopened.Origin, reopened.User.Id);
                await reopened.FlushCashSalesAsync(cache, token);
                Require(cache.FindFiscalConfirmation(returnReceipt.Id)?.DocumentNumber == returnSlot.DocumentNumber
                    && cache.FindPendingRefundPayout(reopened.Origin, reopened.User.Id) is null && !cache.HasPendingEgaisReturn()
                    && cache.FindCashBonusDelta(returnReceipt.Id) == -3750
                    && (await ReadCard()).BalanceKopecks == 1250 && await MarkStatus(UtmEmulator.BonusChequeMark) == EgaisMarkStatus.Available
                    && (await stock.GetBalanceAsync(new GetBalanceRequest { WarehouseId = warehouse, ProductId = bread.Id }, cancellationToken: token))
                        .QuantityMilli == 7000,
                    "a fiscal return for an alcoholic line reverses its earnings and preserves the bonus debit and stock for the other line");

                var uncertain = await MixedBasket(UtmEmulator.UncertainBonusChequeMark);
                await RequireCashError(Pay(uncertain, 1000), CashPaymentError.EgaisOutcomeUnknown);
                await RequireCashError(register.RecoverEgaisCashSaleAsync(new StockCache(file), token), CashPaymentError.EgaisOutcomeUnknown);
                Require((await ReadCard()) is { AvailableKopecks: 250, BalanceKopecks: 1250 }
                    && await MarkStatus(UtmEmulator.UncertainBonusChequeMark) == EgaisMarkStatus.Reserved
                    && fixture.Cheques.Count == postsBefore + 6 && cache.FindFiscalConfirmation(uncertain.ReceiptId) is null,
                    "a lost UTM result leaves the mark and bonuses reserved without resending the cheque");
                var retained = await RetainedReviewAsync(EgaisChequeReviewKind.Sale, uncertain.ReceiptId);
                var reviewer = new Stock.StockClient(admin);
                Require((await reviewer.ReconcileEgaisChequeAsync(retained, cancellationToken: token)).Status == EgaisSaleChequeStatus.Rejected,
                    "a retained rejection resolves the original bonus sale");
                await RequireCashError(register.RecoverEgaisCashSaleAsync(cache, token), CashPaymentError.EgaisRejected);
                Require(!cache.HasPendingEgaisSale() && (await ReadCard()) is { AvailableKopecks: 1250, BalanceKopecks: 1250 }
                    && await MarkStatus(UtmEmulator.UncertainBonusChequeMark) == EgaisMarkStatus.Available
                    && fixture.Cheques.Count == postsBefore + 6,
                    "a reviewed rejection clears the register and releases both server reservations");
                Console.WriteLine("EGAIS cheque reconciliation passed: retained sale, cancellation and fiscal return replies, authorization, conflicts and recovery.");
                Console.WriteLine("EGAIS bonus checkout passed: mixed pricing, server validation, reservation, cancellation, fiscal posting and uncertain UTM result.");
                Console.WriteLine("Register EGAIS cash return passed: partial return from a mixed receipt, restart, fiscal confirmation, cash payout and loyalty.");

                SaleBasket NewBasket() => new(cache, register.Origin, priceType, new DateOnly(2030, 1, 1), warehouse);

                async Task<SaleBasket> MixedBasket(string mark)
                {
                    var draft = NewBasket();
                    Require((await register.ScanEgaisMarkAsync(draft, mark, token)).Status == EgaisMarkStatus.Available, "scan a mixed checkout mark");
                    draft.AddProduct(bread.Id, 1000);
                    draft.SetBonusCard(await ReadCard());
                    draft.CheckAgeDocument(register.User, true);
                    return draft;
                }

                Task<CashReceipt> Pay(SaleBasket draft, long amount) =>
                    register.SaveEgaisCashSaleAsync(cache, draft, warehouse, 19000, device, Connection, token, amount);

                Task<BonusCard> ReadCard() => loyalty.GetBonusCardAsync(new GetBonusCardRequest { Code = cardCode }, cancellationToken: token).ResponseAsync;

                async Task RejectForgedAllocation(SubmitRegisterSaleRequest sale)
                {
                    sale.ReceiptId = NewId();
                    sale.RegisterId = NewId();
                    sale.BonusCard.ReservationId = NewId();
                    var proof = sale.EgaisConfirmation;
                    proof.ReservationId = NewId();
                    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    var bound = await accounts.LoginAsync(new LoginRequest
                    {
                        Login = cashier.User.Login, Password = cashierPassword, RegisterId = sale.RegisterId,
                        RegisterReceiptPublicKey = ByteString.CopyFrom(key.ExportSubjectPublicKeyInfo())
                    }, cancellationToken: token);
                    var boundStock = new Stock.StockClient(BenchmarkAccess.Authorized(channel, bound));
                    await boundStock.ReserveEgaisSaleAsync(new ReserveEgaisSaleRequest
                    {
                        ReceiptId = sale.ReceiptId, RegisterId = sale.RegisterId, WarehouseId = sale.WarehouseId,
                        CacheEpoch = sale.CacheEpoch, ReservationId = proof.ReservationId, Lines = { sale.Lines }, Marks = { proof.Marks }
                    }, cancellationToken: token);
                    sale.Pricing.Lines.Single(line => line.ProductId == bread.Id).BonusPaymentKopecks = 0;
                    sale.Pricing.Lines.Single(line => line.ProductId == bottle).BonusPaymentKopecks = sale.BonusCard.PaymentKopecks;
                    var before = fixture.Cheques.Count;
                    await ExpectErrorAsync(boundStock.SubmitEgaisSaleChequeAsync(new SubmitEgaisSaleChequeRequest
                    {
                        ReceiptId = sale.ReceiptId, RegisterId = sale.RegisterId, CacheEpoch = sale.CacheEpoch, ReservationId = proof.ReservationId,
                        Connection = Connection, FiscalRegisterNumber = proof.FiscalRegisterNumber, FiscalShiftNumber = proof.FiscalShiftNumber,
                        FiscalDocumentNumber = proof.FiscalDocumentNumber, Pricing = sale.Pricing, BonusPayment = sale
                    }, cancellationToken: token).ResponseAsync, StatusCode.FailedPrecondition);
                    Require(fixture.Cheques.Count == before && (await ReadCard()).AvailableKopecks == 2500,
                        "the server refuses to allocate the bonus payment to alcohol before contacting UTM");
                    await boundStock.ReleaseEgaisSaleAsync(new ReleaseEgaisSaleRequest
                    {
                        ReceiptId = sale.ReceiptId, RegisterId = sale.RegisterId, CacheEpoch = sale.CacheEpoch, ReservationId = proof.ReservationId
                    }, cancellationToken: token);
                }

                async Task<EgaisMarkStatus> MarkStatus(string code) =>
                    (await cashierStock.CheckEgaisMarksAsync(new CheckEgaisMarksRequest
                    {
                        WarehouseId = warehouse, Marks = { new EgaisMarkScan { Code = code } }
                    }, cancellationToken: token)).Marks.Single().Status;
            }
            finally
            {
                foreach (var suffix in new[] { "", "-wal", "-shm", ".fiscal", ".fiscal-wal", ".fiscal-shm" })
                {
                    File.Delete(file + suffix);
                }
            }
        }

        async Task VerifyRegisterAsync(string warehouse, string destination)
        {
            var request = new RequestEgaisRegisterBalanceRequest
            {
                Id = NewId(), Connection = Connection, BusinessDate = Date, WarehouseIds = { warehouse, destination }
            };
            await ExpectErrorAsync(cashierInbox.RequestRegisterBalanceAsync(request, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);
            await ExpectErrorAsync(Query(request), StatusCode.FailedPrecondition);
            await exchange.PublishRuleAsync(new IntegrationRule
            {
                Id = NewId(), Adapter = "egais-utm", Operation = "query-register-balance", Enabled = true, EffectiveFrom = Date
            }, cancellationToken: token);
            var unknownWarehouse = request.Clone();
            unknownWarehouse.WarehouseIds[0] = NewId();
            await ExpectErrorAsync(Query(unknownWarehouse), StatusCode.NotFound);

            var same = request.Clone();
            same.WarehouseIds.Clear();
            same.WarehouseIds.Add(new[] { destination, warehouse });
            var issued = await Task.WhenAll(Query(request), Query(same));
            Require(issued.Count(reply => !reply.Duplicate) == 1 && issued.All(reply => reply.Balance.RequestedBy == clerk.User.Id),
                "reordered scopes and concurrent retries use one register query");
            var changed = request.Clone();
            changed.WarehouseIds.RemoveAt(0);
            await ExpectErrorAsync(Query(changed), StatusCode.AlreadyExists);
            changed.Id = NewId();
            await ExpectErrorAsync(Query(changed), StatusCode.ResourceExhausted);
            await ExpectErrorAsync(others.GetRegisterBalanceAsync(new GetEgaisRegisterBalanceRequest
            {
                Id = request.Id, Connection = Connection
            }, cancellationToken: token).ResponseAsync, StatusCode.PermissionDenied);

            EgaisRegisterBalance awaiting;
            do
            {
                awaiting = await Register(0);
                if (awaiting.Status != EgaisRegisterStatus.Queued)
                {
                    break;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(70), token);
            } while (true);
            Require(awaiting.Status == EgaisRegisterStatus.AwaitingReply && Guid.TryParse(awaiting.TransportId, out var transport)
                && fixture.RegisterPosts == 1, "one UTM POST supplies a transport identifier");
            transport = Guid.Parse(awaiting.TransportId);
            fixture.AddRegisterReply(null, DateTimeOffset.UtcNow.AddDays(-1));
            fixture.AddRegisterReply(Guid.NewGuid(), DateTimeOffset.UtcNow);
            fixture.AddRegisterReply(transport, DateTimeOffset.UtcNow, wrongOwner: true);
            Require(await ReadRegisterReplies() == 0 && (await Register(0)).Status == EgaisRegisterStatus.AwaitingReply,
                "a stale uncorrelated answer, an unrelated reply ID and a foreign owner do not match");

            fixture.AddRegisterReply(null, DateTimeOffset.UtcNow, bottleQuantity: "12.0000");
            Require(await ReadRegisterReplies() == 1, "the fresh response without a reply ID is attached to the outstanding query");
            var first = await Register(0);
            var second = await Register(first.NextOffset);
            var third = await Register(second.NextOffset);
            var empty = await Register(third.NextOffset);
            Require(first is { Status: EgaisRegisterStatus.Ready, HasMore: true, NextOffset: 2, LineCount: 5,
                    EgaisBalanceAt.Length: > 0, ComparedAtUtc.Length: > 0 }
                && second is { HasMore: true, NextOffset: 4 } && third is { HasMore: false, NextOffset: 5 }
                && empty is { HasMore: false, NextOffset: 5, Lines.Count: 0 }, "register comparison supports stable pages and reports both times");
            var lines = first.Lines.Concat(second.Lines).Concat(third.Lines).ToDictionary(line => line.Form2Id);
            Require(lines["FB-C1"] is { Status: EgaisRegisterLineStatus.Matched, WarehouseQuantityMilli: 12000 }
                && lines["FB-C2"] is { Status: EgaisRegisterLineStatus.QuantityDiffers, WarehouseQuantityMilli: 1250,
                    EgaisQuantity: "0.1000", EgaisQuantityInStockUnits: "1" }
                && lines["FB-E1"] is { Status: EgaisRegisterLineStatus.Matched, WarehouseQuantityMilli: 1000 }
                && lines["FB-E2"] is { Status: EgaisRegisterLineStatus.OnlyWarehouse, WarehouseQuantityMilli: 750 }
                && lines["FB-X1"].Status == EgaisRegisterLineStatus.OnlyEgais && !lines["FB-X1"].HasWarehouseQuantityMilli,
                "comparison accounts for an exact decimal conversion, both scopes, and missing lines on both sides");
            Require(await ReadRegisterReplies() == 0 && (await Register(0)).Equals(first)
                && (await Query(request)).Duplicate && fixture.RegisterPosts == 1, "repeated refresh and query preserve the report");

            var stock = new Stock.StockClient(admin);
            var balance = await stock.GetBalanceAsync(new GetBalanceRequest { WarehouseId = warehouse, ProductId = lines["FB-C2"].ProductId },
                cancellationToken: token);
            Require(balance.QuantityMilli == 2000, "the regulatory comparison does not change inventory");
            fixture.AddRegisterReply(transport, DateTimeOffset.UtcNow, bottleQuantity: "3.0000");
            Require(await ReadRegisterReplies() == 1
                && (await Register(0)) is { Status: EgaisRegisterStatus.NeedsReview, StatusCode: "register-reply-conflict" },
                "a different document with the exact transport ID is preserved for review");
            Console.WriteLine("EGAIS register passed: roles, throttling, transport, current uncorrelated reply, exact reconciliation, pages and conflicts.");

            Task<RequestEgaisRegisterBalanceReply> Query(RequestEgaisRegisterBalanceRequest input) =>
                inbox.RequestRegisterBalanceAsync(input, cancellationToken: token).ResponseAsync;

            Task<EgaisRegisterBalance> Register(int offset) =>
                inbox.GetRegisterBalanceAsync(new GetEgaisRegisterBalanceRequest
                {
                    Id = request.Id, Connection = Connection, Offset = offset, PageSize = 2
                }, cancellationToken: token).ResponseAsync;

            async Task<int> ReadRegisterReplies()
            {
                var totals = 0;
                var next = 0;
                EgaisRefreshResult result;
                do
                {
                    result = (await Run(Page(next, 20), 1)).Result;
                    totals += result.RegisterRepliesApplied;
                    next = result.NextOffset;
                } while (result.HasMore);
                return totals;
            }
        }

        async Task<EgaisRefresh> Run(RefreshEgaisInboxRequest request, int expectedAttempts)
        {
            await Refresh(request);
            return await Complete(request, expectedAttempts);
        }

        async Task<EgaisRefresh> Complete(RefreshEgaisInboxRequest request, int expectedAttempts)
        {
            while (true)
            {
                var operation = await inbox.GetRefreshAsync(new GetEgaisRefreshRequest { Id = request.Id }, cancellationToken: token);
                if (operation.Status is not (ExchangeStatus.Running or ExchangeStatus.Queued))
                {
                    Require(operation.Status == ExchangeStatus.Succeeded && operation.Attempts == expectedAttempts,
                        $"refresh completed in {expectedAttempts} attempts, got {operation.Status}/{operation.Attempts}/{operation.ResultCode}");
                    return operation;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(70), token);
            }
        }
    }

    private static RefreshEgaisInboxRequest Page(int offset, int size) =>
        new() { Id = NewId(), Connection = Connection, BusinessDate = Date, Offset = offset, PageSize = size };

    private static string NewId() => Guid.CreateVersion7().ToString();

    private sealed class InterruptedFiscalDevice(CashFiscalEmulator device, bool issueDocument) : IEgaisFiscalDevice
    {
        public async Task<FiscalSaleConfirmation> FiscalizeSaleAsync(CashReceipt receipt, CancellationToken token)
        {
            if (issueDocument)
            {
                await device.FiscalizeSaleAsync(receipt, token);
            }
            throw new IOException("Simulated interruption during fiscal issuance.");
        }

        public Task<EgaisFiscalDocument> GetNextEgaisDocumentAsync(CancellationToken token) => device.GetNextEgaisDocumentAsync(token);
        public Task<bool> IsEgaisDocumentUnissuedAsync(CashReceipt receipt, CancellationToken token) => device.IsEgaisDocumentUnissuedAsync(receipt, token);
        public Task<FiscalDeviceStatus> ReadStatusAsync(CancellationToken token) => device.ReadStatusAsync(token);
        public Task<FiscalShift?> GetOpenShiftAsync(CancellationToken token) => device.GetOpenShiftAsync(token);
        public Task<FiscalShift> OpenShiftAsync(Guid operationId, FiscalOperator actor, CancellationToken token) => device.OpenShiftAsync(operationId, actor, token);
        public Task<FiscalShiftReport> ReadXReportAsync(Guid shiftId, FiscalOperator actor, CancellationToken token) => device.ReadXReportAsync(shiftId, actor, token);
        public Task<FiscalShiftReport> CloseShiftAsync(Guid shiftId, FiscalOperator actor, CancellationToken token) => device.CloseShiftAsync(shiftId, actor, token);
        public Task<FiscalShiftReport> ReadLastZReportAsync(CancellationToken token) => device.ReadLastZReportAsync(token);
        public Task<FiscalCashMovement> MoveCashAsync(Guid operationId, Guid shiftId, FiscalOperator actor, FiscalCashMovementKind kind,
            long amountKopecks, CancellationToken token) => device.MoveCashAsync(operationId, shiftId, actor, kind, amountKopecks, token);
        public Task<FiscalCashMovement?> ReadLastCashMovementAsync(CancellationToken token) => device.ReadLastCashMovementAsync(token);
    }

    private static async Task RequireCashError(Task payment, CashPaymentError expected)
    {
        try
        {
            await payment;
        }
        catch (CashPaymentException problem) when (problem.Error == expected)
        {
            return;
        }
        throw new InvalidOperationException($"Cash payment should report {expected}.");
    }

    private static async Task ExpectErrorAsync(Task task, StatusCode expected)
    {
        try
        {
            await task;
        }
        catch (RpcException problem) when (problem.StatusCode == expected)
        {
            return;
        }
        throw new InvalidOperationException($"Expected gRPC status {expected}.");
    }

    private static void Require(bool condition, string description)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"EGAIS acceptance failed: {description}.");
        }
    }
}

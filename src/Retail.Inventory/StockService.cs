using System.Globalization;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Retail.Inventory.V1;
using Retail.Sync;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

[Authorize]
internal sealed partial class StockService(PostgresInventory inventory, IRegisterReceiptAuthority receiptAuthority,
    IEgaisSaleTransport egaisTransport, IRegisterMarkingCheck markingCheck) : Stock.StockBase
{
    private const string ReadRoles = "admin,cashier,stock_clerk,accountant";
    private const string WriteRoles = "admin,stock_clerk";
    private const int MaxLines = 100;
    private const long MaxLineValue = 1_000_000_000_000;

    [Authorize(Roles = WriteRoles)]
    public override Task<AddReferenceReply> AddOrganization(AddReferenceRequest request, ServerCallContext context) =>
        AddReferenceAsync(request, ReferenceKind.Organization, context);

    [Authorize(Roles = WriteRoles)]
    public override Task<AddReferenceReply> AddStore(AddStoreRequest request, ServerCallContext context) =>
        inventory.AddReferenceAsync(Actor(context), ReferenceKind.Store,
            Identity(request.Id, request.Name, request.SourceSystem, request.SourceId),
            RequiredId(request.OrganizationId, "organization_id"), "", context.CancellationToken);

    [Authorize(Roles = ReadRoles)]
    public override Task<ListOrganizationsReply> ListOrganizations(ListOrganizationsRequest request, ServerCallContext context) =>
        inventory.ListOrganizationsAsync(context.CancellationToken);

    [Authorize(Roles = ReadRoles)]
    public override Task<ListStoresReply> ListStores(ListStoresRequest request, ServerCallContext context) =>
        inventory.ListStoresAsync(OptionalId(request.OrganizationId, "organization_id"), context.CancellationToken);

    [Authorize(Roles = WriteRoles)]
    public override Task<AddReferenceReply> AddWarehouse(AddReferenceRequest request, ServerCallContext context) =>
        AddReferenceAsync(request, ReferenceKind.Warehouse, context);

    [Authorize(Roles = WriteRoles)]
    public override Task<AddReferenceReply> AssignWarehouseStore(AssignWarehouseStoreRequest request, ServerCallContext context) =>
        inventory.AssignWarehouseStoreAsync(Actor(context), RequiredId(request.WarehouseId, "warehouse_id"),
            RequiredId(request.StoreId, "store_id"), context.CancellationToken);

    [Authorize(Roles = WriteRoles)]
    public override Task<AddReferenceReply> AddProduct(AddReferenceRequest request, ServerCallContext context) =>
        AddReferenceAsync(request, ReferenceKind.Product, context);

    [Authorize(Roles = WriteRoles)]
    public override Task<AddReferenceReply> AddMeasurementUnit(AddMeasurementUnitRequest request, ServerCallContext context)
    {
        if (request.QuantityDecimals is < 0 or > 3)
        {
            throw Invalid("quantity_decimals must be between 0 and 3.");
        }

        return inventory.AddMeasurementUnitAsync(Actor(context),
            Identity(request.Id, request.Name, request.SourceSystem, request.SourceId), Text(request.Symbol, "symbol", 16),
            request.QuantityDecimals, context.CancellationToken);
    }

    [Authorize(Roles = ReadRoles)]
    public override Task<ListMeasurementUnitsReply> ListMeasurementUnits(ListMeasurementUnitsRequest request,
        ServerCallContext context) => inventory.ListMeasurementUnitsAsync(context.CancellationToken);

    [Authorize(Roles = WriteRoles)]
    public override Task<AddReferenceReply> ConfigureProduct(ConfigureProductRequest request, ServerCallContext context)
    {
        var profile = request.Profile;
        if (profile is null || profile.QuantityKind is not (ProductQuantityKind.Piece or ProductQuantityKind.Weighted))
        {
            throw Invalid("A product profile must specify a piece or weighted quantity kind.");
        }

        if (profile.Alcohol is { } alcohol)
        {
            Text(alcohol.Kind, "alcohol.kind", 100);
            Text(alcohol.ProductKindCode, "alcohol.product_kind_code", 32);
            if (alcohol.VolumeMilliliters <= 0 || alcohol.StrengthHundredthsPercent is < 0 or > 10_000)
            {
                throw Invalid("Alcohol details require a positive volume and strength in the range from 0 to 100 percent.");
            }
        }

        if (request.MarkingGroupId < 0)
        {
            throw Invalid("marking_group_id must be zero or a positive group ID.");
        }

        return inventory.ConfigureProductAsync(Actor(context), RequiredId(request.ProductId, "product_id"),
            RequiredId(profile.UnitId, "unit_id"), profile, request.HasMarkingGroupId ? request.MarkingGroupId : null,
            context.CancellationToken);
    }

    [Authorize(Roles = WriteRoles)]
    public override Task<AddReferenceReply> AddProductBarcode(AddProductBarcodeRequest request, ServerCallContext context) =>
        inventory.AddProductBarcodeAsync(Actor(context), RequiredId(request.ProductId, "product_id"), Barcode(request.Barcode),
            Text(request.SourceSystem, "source_system", 80), Text(request.SourceId, "source_id", 160), context.CancellationToken);

    [Authorize(Roles = ReadRoles)]
    public override Task<ProductDetails> GetProduct(GetProductRequest request, ServerCallContext context) =>
        inventory.ReadProductAsync(RequiredId(request.ProductId, "product_id"), "", context.CancellationToken);

    [Authorize(Roles = ReadRoles)]
    public override Task<ProductDetails> FindProductByBarcode(FindProductByBarcodeRequest request, ServerCallContext context) =>
        inventory.ReadProductAsync(null, Barcode(request.Barcode), context.CancellationToken);

    [Authorize(Roles = WriteRoles)]
    public override Task<DocumentReply> PostReceipt(PostReceiptRequest request, ServerCallContext context)
    {
        var id = RequiredId(request.DocumentId, "document_id");
        var warehouse = RequiredId(request.WarehouseId, "warehouse_id");
        ValidateLineCount(request.Lines.Count);
        var lines = request.Lines.Select(ReadReceiptLine).ToArray();
        ValidateUniqueProducts(lines.Select(line => line.Item.Product));
        return inventory.PostReceiptAsync(Actor(context), id, warehouse, OptionalId(request.SupplierId, "supplier_id"),
            lines, request.ToByteArray(), context.CancellationToken);
    }

    internal static IncomingLine ReadReceiptLine(ReceiptLine line)
    {
        if (line.UnitCostKopecks is < 0 or > MaxLineValue)
        {
            throw Invalid("unit_cost_kopecks must be between 0 and 1000000000000.");
        }
        return new IncomingLine(Sale(line.ProductId, line.QuantityMilli), line.UnitCostKopecks, Expiration(line.ExpirationDate));
    }

    [Authorize(Roles = WriteRoles)]
    public override Task<DocumentReply> PostSale(PostSaleRequest request, ServerCallContext context)
    {
        var id = RequiredId(request.DocumentId, "document_id");
        var warehouse = RequiredId(request.WarehouseId, "warehouse_id");
        ValidateLineCount(request.Lines.Count);
        var lines = request.Lines.Select(line => Sale(line.ProductId, line.QuantityMilli)).ToArray();
        ValidateUniqueProducts(lines.Select(line => line.Product));
        return inventory.PostSaleAsync(Actor(context), id, warehouse, OptionalId(request.CustomerId, "customer_id"),
            lines, request.ToByteArray(), context.CancellationToken);
    }

    [Authorize(Roles = "admin,cashier")]
    public override async Task<SubmitRegisterSaleReply> SubmitRegisterSale(SubmitRegisterSaleRequest request, ServerCallContext context)
    {
        var id = RequiredId(request.ReceiptId, "receipt_id");
        var register = RequirePinRegister(RequiredId(request.RegisterId, "register_id"), context);
        var warehouse = RequiredId(request.WarehouseId, "warehouse_id");
        var customer = OptionalId(request.CustomerId, "customer_id");
        var lines = RegisterSaleLines(request);
        var epoch = RegisterEpoch(request.CacheEpoch);
        EgaisSaleConfirmation? egais = null;
        if (request.EgaisConfirmation is { } marked)
        {
            CheckSessionRegisterId(context, request.RegisterId, requireBound: true);
            if (epoch is null || request.Pricing is null || marked.FiscalRegisterNumber.Length is 0 or > 50
                || marked.FiscalShiftNumber <= 0 || marked.FiscalDocumentNumber <= 0)
            {
                throw Invalid("An EGAIS sale requires pricing, the register database epoch and the fiscal document coordinates.");
            }
            egais = new EgaisSaleConfirmation(RequiredId(marked.ReservationId, "egais_confirmation.reservation_id"),
                marked.FiscalRegisterNumber, marked.FiscalShiftNumber, marked.FiscalDocumentNumber, EgaisScans(marked.Marks, true));
        }
        if (request.BonusCard is not null && (customer is null || request.Pricing is null))
        {
            throw Invalid("A bonus receipt requires a customer and priced lines.");
        }
        if (request.MarkingConfirmation is { } marking)
        {
            RequireMarkedCashSale(request);
            CheckSessionRegisterId(context, request.RegisterId, requireBound: true);
            if (epoch is null || marking.FiscalDocumentNumber <= 0 || marking.ConfirmedAtUnixMilliseconds <= 0)
            {
                throw Invalid("A marked sale requires a fiscal confirmation.");
            }
            RequiredId(marking.AuthorizationId, "marking_confirmation.authorization_id");
            RequiredId(marking.FiscalDeviceId, "marking_confirmation.fiscal_device_id");
            RequiredId(marking.FiscalShiftId, "marking_confirmation.fiscal_shift_id");
        }
        if (request.AgeEvidence is { } age)
        {
            RequiredId(age.AttemptId, "age_evidence.attempt_id");
            // Do not compare to the server clock: valid receipts may be replayed after an outage.
            if (age.CheckedAtUnixMs is <= 0 or > 253402300799999
                || age.Method is not (RegisterAgeMethod.Document or RegisterAgeMethod.Max or RegisterAgeMethod.MaxEmulator))
            {
                throw Invalid("Invalid register age evidence.");
            }
        }
        var payload = request.ToByteArray();
        var checksum = ReceiptChecksum(context, payload);
        var actor = await ReceiptActorAsync(context, register, isReturn: false, payload);
        var result = await inventory.SubmitRegisterSaleAsync(actor, id, register, warehouse, customer, epoch,
            lines, request.Pricing, request.BonusCard, request.CardPayment, egais, request.MarkingConfirmation, request.AgeEvidence, payload,
            context.CancellationToken);
        return AcknowledgeReceipt(result, checksum);
    }

    [Authorize(Roles = "admin,cashier,stock_clerk")]
    public override Task<CheckEgaisMarksReply> CheckEgaisMarks(CheckEgaisMarksRequest request, ServerCallContext context)
    {
        var warehouse = RequiredId(request.WarehouseId, "warehouse_id");
        var scans = EgaisScans(request.Marks, false);
        return inventory.CheckEgaisMarksAsync(warehouse, scans, context.CancellationToken);
    }

    [Authorize(Roles = "admin,cashier")]
    public override Task<ReserveEgaisSaleReply> ReserveEgaisSale(ReserveEgaisSaleRequest request, ServerCallContext context)
    {
        var receipt = RequiredId(request.ReceiptId, "receipt_id");
        var register = CheckSessionRegisterId(context, request.RegisterId);
        var warehouse = RequiredId(request.WarehouseId, "warehouse_id");
        var epoch = RegisterEpoch(request.CacheEpoch) ?? throw Invalid("The register database epoch is required.");
        var reservation = RequiredId(request.ReservationId, "reservation_id");
        var scans = EgaisScans(request.Marks, true);
        var lines = ParseRegisterSaleLines(request.Lines);
        return inventory.ReserveEgaisSaleAsync(Actor(context), receipt, register, warehouse, epoch, reservation, lines, scans,
            context.CancellationToken);
    }

    [Authorize(Roles = "admin,cashier")]
    public override Task<ReleaseEgaisSaleReply> ReleaseEgaisSale(ReleaseEgaisSaleRequest request, ServerCallContext context)
    {
        var receipt = RequiredId(request.ReceiptId, "receipt_id");
        var register = CheckSessionRegisterId(context, request.RegisterId);
        var epoch = RegisterEpoch(request.CacheEpoch) ?? throw Invalid("The register database epoch is required.");
        var reservation = RequiredId(request.ReservationId, "reservation_id");
        return inventory.ReleaseEgaisSaleAsync(Actor(context), receipt, register, epoch, reservation, context.CancellationToken);
    }

    private static Guid CheckSessionRegisterId(ServerCallContext context, string value, bool requireBound = false)
    {
        var register = RequiredId(value, "register_id");
        var bound = context.GetHttpContext().User.FindFirst(IRegisterReceiptAuthority.RegisterClaim)?.Value;
        if (bound is null ? requireBound : !Guid.TryParseExact(bound, "D", out var expected) || expected != register)
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "This session belongs to another register."));
        }
        return register;
    }

    private static (string Code, Guid? Product)[] EgaisScans(IReadOnlyCollection<EgaisMarkScan> marks, bool requireProduct)
    {
        if (marks.Count is < 1 or > 100)
        {
            throw Invalid("Scan between 1 and 100 EGAIS marks.");
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return marks.Select(mark =>
        {
            var code = mark.Code.Trim();
            if (code.Length is 0 or > 256 || code.Any(char.IsControl) || !seen.Add(code))
            {
                throw Invalid("A scanned EGAIS mark is invalid or repeated.");
            }
            return (code, requireProduct ? RequiredId(mark.ProductId, "product_id") : OptionalId(mark.ProductId, "product_id"));
        }).ToArray();
    }

    internal static SaleLineData[] RegisterSaleLines(SubmitRegisterSaleRequest request) =>
        ParseRegisterSaleLines(request.Lines);

    private static SaleLineData[] ParseRegisterSaleLines(IReadOnlyCollection<SaleLine> input)
    {
        ValidateLineCount(input.Count);
        var lines = input.Select(line => Sale(line.ProductId, line.QuantityMilli)).ToArray();
        ValidateUniqueProducts(lines.Select(line => line.Product));
        return lines;
    }

    [Authorize(Roles = "admin,cashier")]
    public override async Task<SubmitRegisterSaleReply> SubmitRegisterReturn(SubmitRegisterReturnRequest request, ServerCallContext context)
    {
        var id = RequiredId(request.ReceiptId, "receipt_id");
        var original = RequiredId(request.OriginalReceiptId, "original_receipt_id");
        var register = request.EgaisConfirmation is null && request.MarkingCodes.Count == 0 ? RequirePinRegister(RequiredId(request.RegisterId, "register_id"), context)
            : CheckSessionRegisterId(context, request.RegisterId, requireBound: true);
        ValidateEgaisReturnConfirmation(request.EgaisConfirmation);
        ValidateMarkedReturn(request, approval: false);
        if (request.EgaisTerminalOperationId.Length != 0)
        {
            if (request.EgaisConfirmation is null || request.CardRefund is null)
            {
                throw Invalid("A replacement terminal operation requires a marked card return.");
            }
            RequiredId(request.EgaisTerminalOperationId, "egais_terminal_operation_id");
        }
        ValidateLineCount(request.Lines.Count);
        var lines = request.Lines.Select(line => Sale(line.ProductId, line.QuantityMilli)).ToArray();
        ValidateUniqueProducts(lines.Select(line => line.Product));
        var payload = request.ToByteArray();
        var checksum = ReceiptChecksum(context, payload);
        var actor = await ReceiptActorAsync(context, register, isReturn: true, payload);
        var result = await inventory.SubmitRegisterReturnAsync(actor, id, register, original, RegisterEpoch(request.CacheEpoch),
            lines, payload, context.CancellationToken);
        return AcknowledgeReceipt(result, checksum);
    }

    private async Task<Guid> ReceiptActorAsync(ServerCallContext context, Guid register, bool isReturn, byte[] payload)
    {
        var key = context.RequestHeaders.GetValue(RegisterReceiptSignature.KeyHeader);
        var signature = context.RequestHeaders.GetValueBytes(RegisterReceiptSignature.SignatureHeader);
        if (key is null && signature is null)
        {
            return Actor(context);
        }

        var bound = context.GetHttpContext().User.FindFirst(IRegisterReceiptAuthority.RegisterClaim)?.Value;
        if (!Guid.TryParseExact(bound, "D", out var registerClaim) || registerClaim != register
            || !Guid.TryParseExact(key, "D", out var keyId) || signature is not { Length: 64 })
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "The receipt proof does not match this register session."));
        }

        var author = await receiptAuthority.FindAuthorAsync(register, keyId, RegisterReceiptSignature.Digest(keyId, isReturn, payload),
            signature, context.CancellationToken);
        return author ?? throw new RpcException(new Status(StatusCode.PermissionDenied, "The original register receipt was not authorized."));
    }

    private static byte[]? ReceiptChecksum(ServerCallContext context, byte[] payload)
    {
        var checksum = context.RequestHeaders.GetValueBytes(SyncChecksum.ReceiptHeader);
        if (checksum is not null && !SyncChecksum.MatchesReceipt(payload, checksum))
        {
            throw new RpcException(new Status(StatusCode.DataLoss, "The receipt checksum does not match the request."));
        }

        return checksum;
    }

    private static SubmitRegisterSaleReply AcknowledgeReceipt(SubmitRegisterSaleReply reply, byte[]? checksum)
    {
        if (checksum is not null)
        {
            reply.ChecksumSha256 = SyncChecksum.ReceiptAcknowledgement(checksum, reply);
        }

        return reply;
    }

    [Authorize(Roles = "manager")]
    public override Task<RegisterReturnApproval> ApproveRegisterReturn(ApproveRegisterReturnRequest request, ServerCallContext context)
    {
        if (request.Receipt is not { } receipt || receipt.ApprovalId.Length != 0
            || receipt.EgaisTerminalOperationId.Length != 0 || !receipt.HasTotalKopecks || !receipt.HasVatKopecks
            || receipt.TotalKopecks < 0 || receipt.VatKopecks < 0 || receipt.VatKopecks > receipt.TotalKopecks
            || receipt.DiscountKopecks < 0 || receipt.DiscountKopecks > long.MaxValue - receipt.TotalKopecks
            || receipt.BonusPaymentKopecks < 0 || receipt.BonusPaymentKopecks > receipt.TotalKopecks
            || !Guid.TryParseExact(request.CashierId, "D", out var cashier))
        {
            throw Invalid("Provide the cashier, return receipt and amounts to approve.");
        }

        var id = RequiredId(receipt.ReceiptId, "receipt_id");
        var original = RequiredId(receipt.OriginalReceiptId, "original_receipt_id");
        var register = RequirePinRegister(RequiredId(receipt.RegisterId, "register_id"), context);
        var epoch = RegisterEpoch(receipt.CacheEpoch) ?? throw Invalid("The register database epoch is required.");
        ValidateEgaisReturnConfirmation(receipt.EgaisConfirmation);
        ValidateMarkedReturn(receipt, approval: true);
        ValidateLineCount(receipt.Lines.Count);
        var lines = receipt.Lines.Select(line => Sale(line.ProductId, line.QuantityMilli)).ToArray();
        ValidateUniqueProducts(lines.Select(line => line.Product));
        return inventory.ApproveRegisterReturnAsync(Actor(context), cashier, id, register, original, epoch, lines,
            receipt.TotalKopecks, receipt.VatKopecks, receipt.HasDiscountKopecks ? receipt.DiscountKopecks : null,
            receipt.HasBonusPaymentKopecks ? receipt.BonusPaymentKopecks : null, receipt.CardRefund, receipt.EgaisConfirmation, receipt.MarkingCodes,
            context.CancellationToken);
    }

    internal static Guid? RegisterEpoch(string epoch) => epoch.Length == 0 ? null
        : Guid.TryParseExact(epoch, "D", out var parsed) ? parsed : throw Invalid("Invalid register database epoch.");

    [Authorize(Roles = WriteRoles)]
    public override Task<DocumentReply> PostCustomerReturn(PostStockReturnRequest request, ServerCallContext context) =>
        PostReturnAsync(request, customerReturn: true, context);

    [Authorize(Roles = WriteRoles)]
    public override Task<DocumentReply> PostSupplierReturn(PostStockReturnRequest request, ServerCallContext context) =>
        PostReturnAsync(request, customerReturn: false, context);

    [Authorize(Roles = WriteRoles)]
    public override Task<DocumentReply> PostWriteOff(PostWriteOffRequest request, ServerCallContext context)
    {
        if (request.Reason.Length != 0)
        {
            Text(request.Reason, "reason", 200);
        }

        return inventory.PostWriteOffAsync(Actor(context), RequiredId(request.DocumentId, "document_id"),
            RequiredId(request.WarehouseId, "warehouse_id"), MovementLines(request.Lines), request.ToByteArray(),
            context.CancellationToken);
    }

    [Authorize(Roles = WriteRoles)]
    public override Task<DocumentReply> PostTransfer(PostTransferRequest request, ServerCallContext context)
    {
        var source = RequiredId(request.FromWarehouseId, "from_warehouse_id");
        var destination = RequiredId(request.ToWarehouseId, "to_warehouse_id");
        if (source == destination)
        {
            throw Invalid("A transfer requires two different warehouses.");
        }

        return inventory.PostTransferAsync(Actor(context), RequiredId(request.DocumentId, "document_id"),
            source, destination, MovementLines(request.Lines), request.ToByteArray(), context.CancellationToken);
    }

    [Authorize(Roles = WriteRoles)]
    public override Task<InventorySnapshot> GetInventorySnapshot(GetBalanceRequest request, ServerCallContext context) =>
        inventory.GetInventorySnapshotAsync(RequiredId(request.WarehouseId, "warehouse_id"),
            RequiredId(request.ProductId, "product_id"), context.CancellationToken);

    [Authorize(Roles = WriteRoles)]
    public override Task<DocumentReply> PostInventoryCount(PostInventoryCountRequest request, ServerCallContext context)
    {
        var id = RequiredId(request.DocumentId, "document_id");
        var warehouse = RequiredId(request.WarehouseId, "warehouse_id");
        if (!Guid.TryParseExact(request.CacheEpoch, "D", out var epoch))
        {
            throw Invalid("cache_epoch must come from the inventory snapshot.");
        }

        ValidateLineCount(request.Lines.Count);
        var lines = request.Lines.Select(Count).ToArray();
        foreach (var group in lines.GroupBy(line => line.Product))
        {
            var ids = group.Select(line => line.LotId).ToArray();
            if (ids.Distinct().Count() != ids.Length || ids.Length > 1 && ids.Contains(0))
            {
                throw Invalid("Count a product as a whole or specify distinct lots of that product.");
            }
        }

        return inventory.PostInventoryCountAsync(Actor(context), id, warehouse, epoch, lines, request.ToByteArray(),
            context.CancellationToken);
    }

    [Authorize(Roles = "admin,stock_clerk,accountant")]
    public override Task<InventoryCount> GetInventoryCount(GetInventoryCountRequest request, ServerCallContext context) =>
        inventory.GetInventoryCountAsync(RequiredId(request.DocumentId, "document_id"), context.CancellationToken);

    private static CountLine Count(InventoryCountLine line)
    {
        if (line.CountedQuantityMilli is < 0 or > MaxLineValue || line.LotId < 0
            || !line.HasExpectedRevision || line.ExpectedRevision < 0)
        {
            throw Invalid("Invalid counted quantity, lot ID or snapshot revision.");
        }

        if (line.SurplusUnitCostKopecks is < 0 or > MaxLineValue
            || line.LotId != 0 && (line.HasSurplusUnitCostKopecks || line.SurplusExpirationDate.Length != 0))
        {
            throw Invalid("Surplus cost and expiration are only for a newly discovered lot.");
        }

        return new CountLine(RequiredId(line.ProductId, "product_id"), line.CountedQuantityMilli, line.ExpectedRevision,
            line.LotId, line.HasSurplusUnitCostKopecks ? line.SurplusUnitCostKopecks : null, Expiration(line.SurplusExpirationDate));
    }

    private static MovementLine[] MovementLines(IReadOnlyCollection<StockMovementLine> lines)
    {
        ValidateLineCount(lines.Count);
        return lines.Select(line =>
        {
            if (line.LotId < 0)
            {
                throw Invalid("lot_id must be zero or a positive lot ID.");
            }

            return new MovementLine(Sale(line.ProductId, line.QuantityMilli), line.LotId);
        }).ToArray();
    }

    private Task<DocumentReply> PostReturnAsync(PostStockReturnRequest request, bool customerReturn,
        ServerCallContext context)
    {
        var id = RequiredId(request.DocumentId, "document_id");
        var original = RequiredId(request.OriginalDocumentId, "original_document_id");
        ValidateLineCount(request.Lines.Count);
        var lines = request.Lines.Select(line => Sale(line.ProductId, line.QuantityMilli)).ToArray();
        ValidateUniqueProducts(lines.Select(line => line.Product));
        return inventory.PostReturnAsync(Actor(context), id, original, customerReturn, lines, request.ToByteArray(),
            context.CancellationToken);
    }

    [Authorize(Roles = WriteRoles)]
    public override Task<DocumentReply> ReverseDocument(ReverseDocumentRequest request, ServerCallContext context) =>
        inventory.ReverseAsync(Actor(context), RequiredId(request.DocumentId, "document_id"),
            RequiredId(request.ReversesDocumentId, "reverses_document_id"), request.ToByteArray(),
            context.CancellationToken);

    [Authorize(Roles = "admin,stock_clerk,accountant")]
    public override Task<InventoryDocument> GetDocument(GetDocumentRequest request, ServerCallContext context) =>
        inventory.GetDocumentAsync(RequiredId(request.DocumentId, "document_id"), context.CancellationToken);

    [Authorize(Roles = "admin,stock_clerk,accountant")]
    public override Task<GetDocumentCounterpartyReply> GetDocumentCounterparty(GetDocumentCounterpartyRequest request,
        ServerCallContext context) =>
        inventory.GetDocumentCounterpartyAsync(RequiredId(request.DocumentId, "document_id"), context.CancellationToken);

    [Authorize(Roles = ReadRoles)]
    public override Task<GetBalanceReply> GetBalance(GetBalanceRequest request, ServerCallContext context) =>
        inventory.GetBalanceAsync(RequiredId(request.WarehouseId, "warehouse_id"),
            RequiredId(request.ProductId, "product_id"), context.CancellationToken);

    [Authorize(Roles = ReadRoles)]
    public override Task<ListWarehousesReply> ListWarehouses(ListWarehousesRequest request, ServerCallContext context) =>
        inventory.ListWarehousesAsync(OptionalId(request.StoreId, "store_id"), context.CancellationToken);

    [Authorize(Roles = ReadRoles)]
    public override async Task<SyncStockReply> SyncStock(SyncStockRequest request, ServerCallContext context)
    {
        var warehouse = RequiredId(request.WarehouseId, "warehouse_id");
        if (request.AfterRevision < 0 || request.PageSize is < 0 or > 200
            || request.CacheEpoch.Length != 0 && !Guid.TryParseExact(request.CacheEpoch, "D", out _)
            || request.CacheEpoch.Length == 0 && request.AfterRevision != 0)
        {
            throw Invalid("Invalid stock cursor, cache epoch or page size.");
        }

        var page = await inventory.SyncStockAsync(warehouse, request.CacheEpoch, request.AfterRevision,
            request.PageSize == 0 ? 100 : request.PageSize, context.CancellationToken);
        if (request.RequireChecksum)
        {
            page.ChecksumSha256 = SyncChecksum.Stock(request, page);
        }
        return page;
    }

    [Authorize(Roles = ReadRoles)]
    public override async Task<SyncCatalogReply> SyncCatalog(SyncCatalogRequest request, ServerCallContext context)
    {
        Guid? epoch = null;
        if (request.CacheEpoch.Length != 0)
        {
            if (!Guid.TryParseExact(request.CacheEpoch, "D", out var parsed))
            {
                throw Invalid("Invalid catalog cache epoch.");
            }

            epoch = parsed;
        }

        if (request.AfterRevision < 0 || request.PageSize is < 0 or > 200 || epoch is null && request.AfterRevision != 0)
        {
            throw Invalid("Invalid catalog cursor or page size.");
        }

        var page = await inventory.SyncCatalogAsync(epoch, request.AfterRevision, request.PageSize == 0 ? 100 : request.PageSize,
            context.CancellationToken);
        if (request.RequireChecksum)
        {
            page.ChecksumSha256 = SyncChecksum.Catalog(request, page);
        }
        return page;
    }

    private Task<AddReferenceReply> AddReferenceAsync(AddReferenceRequest request, ReferenceKind kind,
        ServerCallContext context)
    {
        if (request.Barcode.Length != 0)
        {
            if (kind != ReferenceKind.Product)
            {
                throw Invalid("barcode is only valid for a product.");
            }

            Barcode(request.Barcode);
        }

        if (request.StoreId.Length != 0 && kind != ReferenceKind.Warehouse)
        {
            throw Invalid("store_id is only valid for a warehouse.");
        }

        return inventory.AddReferenceAsync(Actor(context), kind,
            Identity(request.Id, request.Name, request.SourceSystem, request.SourceId),
            OptionalId(request.StoreId, "store_id"), request.Barcode, context.CancellationToken);
    }

    private static string Barcode(string value)
    {
        if (value.Length is not (8 or 12 or 13 or 14) || !value.All(char.IsAsciiDigit))
        {
            throw Invalid("barcode must contain 8, 12, 13 or 14 digits.");
        }

        return value;
    }

    private static SaleLineData Sale(string product, long quantity)
    {
        if (quantity is <= 0 or > MaxLineValue)
        {
            throw Invalid("quantity_milli must be between 1 and 1000000000000.");
        }

        return new SaleLineData(RequiredId(product, "product_id"), quantity);
    }

    private static DateOnly? Expiration(string value) =>
        value.Length == 0 ? null
        : DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            && date != DateOnly.MinValue && date != DateOnly.MaxValue ? date
        : throw Invalid("expiration_date must be empty or a date in yyyy-MM-dd format.");

    private static void ValidateLineCount(int count)
    {
        if (count is < 1 or > MaxLines)
        {
            throw Invalid($"A document must contain 1 to {MaxLines} lines.");
        }
    }

    private static void ValidateUniqueProducts(IEnumerable<Guid> products)
    {
        var seen = new HashSet<Guid>();
        if (products.Any(product => !seen.Add(product)))
        {
            throw Invalid("Each product may occur once in a document.");
        }
    }

}

internal enum ReferenceKind { Organization, Store, Warehouse, Product, PriceType }

internal sealed record SaleLineData(Guid Product, long Quantity);

internal sealed record IncomingLine(SaleLineData Item, long UnitCost, DateOnly? Expiration);

internal sealed record MovementLine(SaleLineData Item, long LotId);

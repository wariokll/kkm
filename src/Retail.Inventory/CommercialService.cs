using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

[Authorize(Roles = "admin,cashier,stock_clerk,accountant")]
internal sealed class CommercialService(PostgresInventory inventory) : Commercial.CommercialBase
{
    [Authorize(Roles = "admin,stock_clerk,accountant")]
    public override Task<AddReferenceReply> AddCounterparty(AddCounterpartyRequest request, ServerCallContext context)
    {
        if (!request.Supplier && !request.Customer)
        {
            throw Invalid("A counterparty must be a supplier, a customer or both.");
        }

        var taxId = request.TaxId.Length == 0 ? "" : Text(request.TaxId, "tax_id", 32);
        return inventory.AddCounterpartyAsync(Actor(context),
            Identity(request.Id, request.Name, request.SourceSystem, request.SourceId),
            taxId, request.Supplier, request.Customer, context.CancellationToken);
    }

    [Authorize(Roles = "admin,stock_clerk,accountant")]
    public override Task<ListCounterpartiesReply> ListCounterparties(ListCounterpartiesRequest request, ServerCallContext context)
    {
        if (request.Role is not (CounterpartyRole.Unspecified or CounterpartyRole.Supplier or CounterpartyRole.Customer))
        {
            throw Invalid("Invalid counterparty role filter.");
        }

        return inventory.ListCounterpartiesAsync(request.Role, context.CancellationToken);
    }

    [Authorize(Roles = "admin,stock_clerk")]
    public override Task<AddReferenceReply> AddPriceType(AddReferenceRequest request, ServerCallContext context)
    {
        if (request.Barcode.Length != 0 || request.StoreId.Length != 0)
        {
            throw Invalid("Barcode and store ID do not apply to a price type.");
        }

        return inventory.AddReferenceAsync(Actor(context), ReferenceKind.PriceType,
            Identity(request.Id, request.Name, request.SourceSystem, request.SourceId), null, "", context.CancellationToken);
    }

    public override Task<ListPriceTypesReply> ListPriceTypes(ListPriceTypesRequest request, ServerCallContext context) =>
        inventory.ListPriceTypesAsync(context.CancellationToken);

    [Authorize(Roles = "admin,accountant")]
    public override Task<AddReferenceReply> AddVatRate(VatRate request, ServerCallContext context)
    {
        if (request.Treatment is not (VatTreatment.Rate or VatTreatment.WithoutVat)
            || request.RateBasisPoints is < 0 or > 10000
            || request.Treatment == VatTreatment.WithoutVat && request.RateBasisPoints != 0)
        {
            throw Invalid("Invalid VAT treatment or percentage.");
        }

        return inventory.AddVatRateAsync(Actor(context),
            Identity(request.Id, request.Name, request.SourceSystem, request.SourceId), VatCode(request.Code),
            request.Treatment, request.RateBasisPoints, Date(request.EffectiveFrom, "effective_from"),
            context.CancellationToken);
    }

    public override Task<ListVatRatesReply> ListVatRates(ListVatRatesRequest request, ServerCallContext context) =>
        inventory.ListVatRatesAsync(request.Code.Length == 0 ? "" : VatCode(request.Code), context.CancellationToken);

    [Authorize(Roles = "admin,stock_clerk")]
    public override Task<AddReferenceReply> SetProductPrice(ProductPrice request, ServerCallContext context)
    {
        if (request.AmountKopecks < 0 || request.DiscountBasisPoints is < 0 or > 10000)
        {
            throw Invalid("Provide a nonnegative amount_kopecks and discount_basis_points between 0 and 10000.");
        }

        VatCode(request.VatCode);
        Text(request.SourceSystem, "source_system", 80);
        Text(request.SourceId, "source_id", 160);
        return inventory.SetProductPriceAsync(Actor(context), RequiredId(request.Id, "id"),
            RequiredId(request.ProductId, "product_id"), RequiredId(request.PriceTypeId, "price_type_id"),
            Date(request.EffectiveFrom, "effective_from"), request, context.CancellationToken);
    }

    public override Task<GetProductPriceReply> GetProductPrice(GetProductPriceRequest request, ServerCallContext context) =>
        inventory.GetProductPriceAsync(RequiredId(request.ProductId, "product_id"),
            RequiredId(request.PriceTypeId, "price_type_id"), Date(request.AsOf, "as_of"), context.CancellationToken);

    [Authorize(Roles = "admin,stock_clerk")]
    public override Task<DocumentReply> PostDiscountPreservingRevaluation(PostRevaluationRequest request, ServerCallContext context) =>
        PostRevaluation(request, context);

    [Authorize(Roles = "admin,stock_clerk")]
    public override Task<DocumentReply> PostRevaluation(PostRevaluationRequest request, ServerCallContext context)
    {
        var id = RequiredId(request.DocumentId, "document_id");
        var type = RequiredId(request.PriceTypeId, "price_type_id");
        var effectiveFrom = Date(request.EffectiveFrom, "effective_from");
        if (request.Lines.Count is < 1 or > 100)
        {
            throw Invalid("A revaluation must contain between 1 and 100 lines.");
        }

        var lines = request.Lines.Select(line =>
        {
            if (!line.HasAmountKopecks || line.AmountKopecks < 0)
            {
                throw Invalid("Specify a nonnegative amount_kopecks.");
            }

            return new RevaluationPriceChange(RequiredId(line.ProductId, "product_id"), line.AmountKopecks,
                OptionalId(line.ExpectedPriceId, "expected_price_id"));
        }).ToArray();
        if (lines.Select(line => line.Product).Distinct().Count() != lines.Length)
        {
            throw Invalid("Each product may occur once in a revaluation.");
        }

        return inventory.PostRevaluationAsync(Actor(context), id, type, effectiveFrom, lines, request.ToByteArray(),
            context.CancellationToken);
    }

    [Authorize(Roles = "admin,stock_clerk,accountant")]
    public override Task<Revaluation> GetRevaluation(GetDocumentRequest request, ServerCallContext context) =>
        inventory.GetRevaluationAsync(RequiredId(request.DocumentId, "document_id"), context.CancellationToken);

    private static string VatCode(string code)
    {
        if (code.Length is < 1 or > 64 || !code.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-'))
        {
            throw Invalid("VAT code must contain 1 to 64 ASCII letters, digits, dots, underscores or hyphens.");
        }

        return code;
    }
}

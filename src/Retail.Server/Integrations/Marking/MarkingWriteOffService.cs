using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Retail.Integrations.V1;
using Retail.Inventory;
using Retail.Marking;
using Retail.Marking.V1;
using static Retail.Server.Integrations.IntegrationService;
using static Retail.Server.Integrations.IntegrationStore;

namespace Retail.Server.Integrations.Marking;

internal sealed partial class MarkingService
{
    private static readonly JsonSerializerOptions BatchWriteOffJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    [Authorize(Roles = "admin,stock_clerk")]
    public override async Task<PrepareMarkingWriteOffReply> PrepareWriteOff(PrepareMarkingWriteOffRequest request, ServerCallContext context)
    {
        var draft = await BuildWriteOffAsync(request, context.CancellationToken);
        return new PrepareMarkingWriteOffReply
        {
            Document = ByteString.CopyFrom(draft.Document), DocumentSha256 = ByteString.CopyFrom(SHA256.HashData(draft.Document)),
            DocumentType = draft.DocumentType ?? GisMtWriteOffAdapter.UnitDocumentType
        };
    }

    [Authorize(Roles = "admin,stock_clerk")]
    public override async Task<SubmitMarkingWriteOffReply> SubmitWriteOff(SubmitMarkingWriteOffRequest request, ServerCallContext context)
    {
        if (request.WriteOff is null || request.DetachedSignature.Length is < 1 or > 16_384)
        {
            throw Failure(StatusCode.InvalidArgument, "Provide the write-off and its detached signature.");
        }
        var draft = await BuildWriteOffAsync(request.WriteOff, context.CancellationToken);
        if (!request.DocumentSha256.Span.SequenceEqual(SHA256.HashData(draft.Document)))
        {
            throw Failure(StatusCode.FailedPrecondition, "The signed document must match the prepared write-off.");
        }
        var delivery = new GisMtWriteOffPayload(draft.Group, gisMt.Inn, draft.Document, request.DetachedSignature.ToByteArray(),
            draft.Request.ToByteArray(), draft.DocumentType);
        var payload = JsonSerializer.SerializeToUtf8Bytes(delivery);
        if (payload.Length > 32_768)
        {
            throw Failure(StatusCode.InvalidArgument, "This write-off is larger than 32 KiB. Reduce the number of packages.");
        }

        var actor = Actor(context);
        var token = context.CancellationToken;
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var enqueued = await exchange.EnqueueAsync(connection, transaction, draft.Id, actor, draft.Date,
            new EnqueueIntegrationRequest
            {
                Id = draft.Id.ToString(), Adapter = GisMtWriteOffAdapter.AdapterName, Operation = GisMtWriteOffAdapter.Operation,
                BusinessDate = draft.Request.ActionDate, Payload = ByteString.CopyFrom(payload)
            }, gisMt.Available, token);
        if (!enqueued.Duplicate)
        {
            await writeOffs.ReserveAsync(transaction, draft.Id, actor, draft.Warehouse, draft.Request.ProductGroup,
                draft.Packages, delivery.Selection, token);
        }
        await transaction.CommitAsync(token);
        return new SubmitMarkingWriteOffReply
        {
            Duplicate = enqueued.Duplicate, Status = await StatusAsync(enqueued.Operation, draft.Id, token)
        };
    }

    [Authorize(Roles = "admin,stock_clerk")]
    public override async Task<MarkingWriteOffStatus> GetWriteOff(GetMarkingWriteOffRequest request, ServerCallContext context)
    {
        var id = RequiredId(request.Id);
        var operation = await exchange.GetOperationAsync(id, context.CancellationToken);
        if (operation is null || operation.Adapter != GisMtWriteOffAdapter.AdapterName || operation.Operation != GisMtWriteOffAdapter.Operation)
        {
            throw Failure(StatusCode.NotFound, "The marking write-off does not exist.");
        }
        if (operation.RequestedBy != Actor(context).ToString() && !context.GetHttpContext().User.IsInRole("admin"))
        {
            throw Failure(StatusCode.PermissionDenied, "The write-off belongs to another employee.");
        }
        return await StatusAsync(operation, id, context.CancellationToken);
    }

    [Authorize(Roles = "admin")]
    public override async Task<MarkingWriteOffStatus> ReconcileWriteOff(ReconcileMarkingWriteOffRequest request, ServerCallContext context)
    {
        var id = RequiredId(request.Id);
        Guid? candidate = request.ExternalDocumentId.Length == 0 ? null : RequiredId(request.ExternalDocumentId);
        var token = context.CancellationToken;
        var record = await exchange.ReadForReconciliationAsync(id, GisMtWriteOffAdapter.AdapterName, GisMtWriteOffAdapter.Operation, token);
        if (record is null)
        {
            var status = await GetWriteOff(new GetMarkingWriteOffRequest { Id = request.Id }, context);
            if (status.State is MarkingWriteOffState.Posted or MarkingWriteOffState.Rejected)
            {
                if (candidate.HasValue && candidate.ToString() != status.ExternalDocumentId)
                {
                    throw Failure(StatusCode.FailedPrecondition, "The write-off has already completed with a different document.");
                }
                return status;
            }
            throw Failure(StatusCode.FailedPrecondition, "The write-off is still being processed by the queue.");
        }
        if (!gisMt.Available || secrets.Get(record.Value.SecretReference) is not { Length: > 0 } secret)
        {
            throw Failure(StatusCode.FailedPrecondition, "The GIS MT connection or token is unavailable.");
        }
        var payload = JsonSerializer.Deserialize<GisMtWriteOffPayload>(record.Value.Payload)
            ?? throw new InvalidDataException("A GIS MT write-off payload was not saved.");
        try
        {
            await gisMt.ReconcileAsync(id, candidate, payload, secret, token);
        }
        catch (Exception problem) when (problem is HttpRequestException or JsonException or InvalidDataException)
        {
            throw Failure(StatusCode.Unavailable, "GIS MT did not return verifiable document information.");
        }
        if ((await writeOffs.ReadDispatchAsync(id, token)).Accepted is { } accepted)
        {
            await exchange.FinishReconciliationAsync(id, Actor(context), GisMtWriteOffAdapter.AdapterName,
                GisMtWriteOffAdapter.Operation, accepted, token);
        }
        return await GetWriteOff(new GetMarkingWriteOffRequest { Id = request.Id }, context);
    }

    private async Task<MarkingWriteOffStatus> StatusAsync(IntegrationOperation operation, Guid id, CancellationToken token)
    {
        var dispatch = await writeOffs.ReadDispatchAsync(id, token);
        var state = dispatch.Accepted switch
        {
            true => MarkingWriteOffState.Posted,
            false => MarkingWriteOffState.Rejected,
            _ when operation.Status == ExchangeStatus.NeedsReview => MarkingWriteOffState.NeedsReview,
            _ => MarkingWriteOffState.Pending
        };
        return new MarkingWriteOffStatus
        {
            Id = id.ToString(), State = state, ExternalDocumentId = dispatch.ExternalId?.ToString() ?? "",
            Code = dispatch.Accepted is { } accepted ? accepted ? "gis-mt-accepted" : "gis-mt-rejected" : operation.ResultCode
        };
    }

    private async Task<WriteOffDraft> BuildWriteOffAsync(PrepareMarkingWriteOffRequest request, CancellationToken token)
    {
        if (!gisMt.Available)
        {
            throw Failure(StatusCode.FailedPrecondition, "Configure the GIS MT connection and participant first.");
        }
        var id = RequiredId(request.Id);
        var warehouse = RequiredId(request.WarehouseId);
        var date = RequiredDate(request.ActionDate);
        var group = GisMtConnection.Group(request.ProductGroup)
            ?? throw Failure(StatusCode.InvalidArgument, "This write-off supports milk and packaged water.");
        var action = request.Reason switch
        {
            MarkingWriteOffReason.Expiration => "EXPIRATION",
            MarkingWriteOffReason.Destruction => "DESTRUCTION",
            _ => throw Failure(StatusCode.InvalidArgument, "Specify expiration or destruction.")
        };
        if (request.Packages.Count is < 1 or > 100)
        {
            throw Failure(StatusCode.InvalidArgument, "Provide 1 to 100 packages.");
        }

        var identities = new HashSet<string>(StringComparer.Ordinal);
        var canonical = new PrepareMarkingWriteOffRequest
        {
            Id = id.ToString(), WarehouseId = warehouse.ToString(), ActionDate = request.ActionDate,
            ProductGroup = request.ProductGroup, Reason = request.Reason
        };
        foreach (var package in request.Packages.OrderBy(item => item.DataMatrix, StringComparer.Ordinal))
        {
            if (package.LotId <= 0 || !MarkingDataMatrix.TryGetGtin(package.DataMatrix, out _)
                || !identities.Add(MarkingDataMatrix.Identity(package.DataMatrix)) || package.WeightGrams is < 0 or > 999_999_999)
            {
                throw Failure(StatusCode.InvalidArgument, "Provide distinct Data Matrix codes, lot selections and valid package weights.");
            }
            canonical.Packages.Add(new MarkingWriteOffPackage
            {
                LotId = package.LotId, DataMatrix = package.DataMatrix, WeightGrams = package.WeightGrams
            });
        }
        var batches = await writeOffs.ReadProductionBatchesAsync(warehouse, canonical.Packages.Select(item => item.LotId).Distinct().ToArray(), token);
        var packages = canonical.Packages.Select(item => new MarkingWriteOffSelection(item.LotId,
            MarkingDataMatrix.Identity(item.DataMatrix), batches.GetValueOrDefault(item.LotId, ""))).ToArray();
        if (batches.Count > 0)
        {
            if (group != "milk" || packages.Any(item => !GisMtIncomingReceipts.IsProductionBatch(item.ProductionBatch, item.Identity.Substring(2, 14))))
            {
                throw Failure(StatusCode.InvalidArgument, "Select only numbered dairy batches with matching GTINs for batch write-off.");
            }
            if (request.Act is not { } act || string.IsNullOrWhiteSpace(act.Number) || act.Number.Length > 255)
            {
                throw Failure(StatusCode.InvalidArgument, "Provide the number and date of the primary write-off act.");
            }
            RequiredDate(act.Date);
            canonical.Act = new MarkingWriteOffAct { Number = act.Number.Trim(), Date = act.Date };
            return new WriteOffDraft(id, warehouse, date, group, canonical, BuildBatchWriteOff(canonical, action, packages),
                packages, GisMtWriteOffAdapter.BatchDocumentType);
        }
        if (request.Act is not null || canonical.Packages.Any(item => item.WeightGrams > 0))
        {
            throw Failure(StatusCode.InvalidArgument, "An act and package weights are supported for production batch write-offs.");
        }

        var document = JsonSerializer.SerializeToUtf8Bytes(new
        {
            inn = gisMt.Inn, action, action_date = request.ActionDate, document_type = "OTHER",
            document_number = id.ToString(), document_date = request.ActionDate,
            primary_document_custom_name = "Акт списания",
            products = packages.Select(item => new { cis = item.Identity })
        });
        return new WriteOffDraft(id, warehouse, date, group, canonical, document, packages, null);
    }

    private byte[] BuildBatchWriteOff(PrepareMarkingWriteOffRequest request, string action, MarkingWriteOffSelection[] packages)
    {
        var weights = request.Packages.Zip(packages, (scan, selection) => (scan.WeightGrams, selection.ProductionBatch))
            .ToLookup(item => item.ProductionBatch[..14], item => item);
        if (weights.Any(gtin => gtin.Any(item => item.WeightGrams > 0) && gtin.Any(item => item.WeightGrams == 0)))
        {
            throw Failure(StatusCode.InvalidArgument, "Provide a weight for every selected package of the variable-weight GTIN.");
        }
        var products = weights.SelectMany(gtin => gtin.GroupBy(item => item.ProductionBatch).Select(batch =>
        {
            var grams = batch.Sum(item => (long)item.WeightGrams);
            if (grams > 999_999_999)
            {
                throw Failure(StatusCode.InvalidArgument, "The total weight of each batch must be at most 999999999 grams.");
            }
            return new { gtin = gtin.Key, gtin_quantity = batch.Count(), part_number = batch.Key, gtin_weight = grams == 0 ? (long?)null : grams };
        })).OrderBy(item => item.part_number, StringComparer.Ordinal).ToArray();
        var destruction = request.Reason == MarkingWriteOffReason.Destruction;
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            inn = gisMt.Inn, action, action_date = request.ActionDate, document_type = destruction ? "DESTRUCTION_ACT" : "OTHER",
            document_number = request.Act.Number, document_date = request.Act.Date,
            primary_document_custom_name = destruction ? null : "Акт списания", products
        }, BatchWriteOffJson);
    }

    private sealed record WriteOffDraft(Guid Id, Guid Warehouse, DateOnly Date, string Group, PrepareMarkingWriteOffRequest Request,
        byte[] Document, IReadOnlyList<MarkingWriteOffSelection> Packages, string? DocumentType);
}

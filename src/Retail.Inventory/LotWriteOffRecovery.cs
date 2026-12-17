using System.Data;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Npgsql;
using Retail.Inventory.V1;
using static Retail.Inventory.InventoryRequest;

namespace Retail.Inventory;

internal sealed partial class StockService
{
    internal const string WriteOffRecoveryFormat = "lot-write-off-recovery-v1";

    private static void RequireIsolatedWriteOffRecovery(ServerCallContext context)
    {
        // This is a separate synthetic lab workflow; normal deployments keep the legacy RPC.
        var http = context.GetHttpContext();
        if (Environment.GetEnvironmentVariable("RETAIL_SERVER_ISOLATED_LOT_WRITE_OFF_RECOVERY") != "1"
            || http.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address))
            throw new RpcException(new Status(StatusCode.Unimplemented,"Isolated lot write-off recovery is not enabled."));
    }

    [Authorize(Roles = WriteRoles)]
    public override Task<LotWriteOffRecoveryReply> CheckLotWriteOffRecovery(CheckLotWriteOffRecoveryRequest request,
        ServerCallContext context)
    {
        RequireIsolatedWriteOffRecovery(context);
        if (request.DocumentId.Length == 0 && request.ExpectedInventoryEpoch.Length == 0 && request.ExactRequestSha256.IsEmpty)
            return inventory.CheckLotWriteOffRecoveryAsync(Actor(context),null,null,ByteString.Empty,context.CancellationToken);

        var id = RequiredId(request.DocumentId,"document_id");
        if (!Guid.TryParseExact(request.ExpectedInventoryEpoch,"D",out var epoch) || epoch == Guid.Empty
            || request.ExactRequestSha256.Length != 32)
            throw Invalid("An exact write-off recovery check requires the inventory epoch and request SHA-256.");
        return inventory.CheckLotWriteOffRecoveryAsync(Actor(context),epoch,id,request.ExactRequestSha256,context.CancellationToken);
    }

    [Authorize(Roles = WriteRoles)]
    public override Task<LotWriteOffRecoveryReply> PostRecoverableLotWriteOff(RecoverableLotWriteOffRequest request,
        ServerCallContext context)
    {
        RequireIsolatedWriteOffRecovery(context);
        var actor = Actor(context);
        if (request.EmployeeId != actor.ToString())
            throw new RpcException(new Status(StatusCode.PermissionDenied,"The write-off belongs to a different employee."));
        if (request.Format != WriteOffRecoveryFormat || request.CalculateSize() > 1500 || request.WriteOff.Length is < 1 or > 1024
            || !Guid.TryParseExact(request.InventoryEpoch,"D",out var epoch) || epoch == Guid.Empty
            || request.UninterruptedInstance.Length != 64 || !request.UninterruptedInstance.All(char.IsAsciiHexDigitLower))
            throw Invalid("Invalid write-off recovery binding.");

        PostWriteOffRequest body;
        try { body = PostWriteOffRequest.Parser.ParseFrom(request.WriteOff); }
        catch (InvalidProtocolBufferException) { throw Invalid("Invalid write-off recovery content."); }

        if (body.Lines.Count != 1 || body.Lines[0].LotId <= 0 || !OrdinaryExpiryLotCode.TryParse(request.LotCode,out var lot)
            || lot.LotId != body.Lines[0].LotId || !body.ToByteArray().AsSpan().SequenceEqual(request.WriteOff.Span))
            throw Invalid("Exactly one canonical selected-lot line is required.");
        Text(body.Reason,"reason",200);
        return inventory.PostRecoverableLotWriteOffAsync(actor,epoch,request.UninterruptedInstance,
            RequiredId(body.DocumentId,"document_id"),RequiredId(body.WarehouseId,"warehouse_id"),
            MovementLines(body.Lines),lot,request.ToByteArray(),context.CancellationToken);
    }
}

internal sealed partial class PostgresInventory
{
    private readonly string writeOffProcess = Guid.NewGuid().ToString("N");
    private readonly object writeOffFence = new();
    private readonly HashSet<Guid> writeOffAttempts = [];
    private const int MaxWriteOffAttempts = 65536;

    public async Task<LotWriteOffRecoveryReply> CheckLotWriteOffRecoveryAsync(Guid actor, Guid? epoch, Guid? id,
        ByteString digest, CancellationToken token)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead,token);
        var scope = await GetWriteOffRecoveryScope(transaction,actor,epoch,token);
        if (id is null) return scope;
        scope.DocumentId = id.Value.ToString();
        scope.ExactRequestSha256 = digest;
        await using var statement = Command(transaction,"""
            SELECT doc.kind, doc.request, EXISTS (SELECT 1 FROM inventory_document WHERE reverses = doc.id)
            FROM inventory_document AS doc WHERE doc.id = $1;
            """,id.Value);
        await using var row = await statement.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
        {
            scope.Outcome = LotWriteOffRecoveryOutcome.Missing;
            lock (writeOffFence)
                scope.MayRetryExactRequest = writeOffAttempts.Count < MaxWriteOffAttempts && !writeOffAttempts.Contains(id.Value);
            return scope;
        }
        var body = row.GetFieldValue<byte[]>(1);
        scope.Outcome = row.GetString(0) == "write_off" && MatchesRecovery(body,actor,scope.InventoryEpoch,digest)
            ? (row.GetBoolean(2) ? LotWriteOffRecoveryOutcome.Reversed : LotWriteOffRecoveryOutcome.Posted)
            : LotWriteOffRecoveryOutcome.Conflict;
        return scope;
    }

    private static bool MatchesRecovery(byte[] body, Guid actor, string epoch, ByteString digest)
    {
        if (body.Length > 1500 || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(body),digest.Span)) return false;
        try
        {
            var envelope = RecoverableLotWriteOffRequest.Parser.ParseFrom(body);
            return envelope.Format == StockService.WriteOffRecoveryFormat && envelope.EmployeeId == actor.ToString()
                && envelope.InventoryEpoch == epoch;
        }
        catch (InvalidProtocolBufferException) { return false; }
    }

    private async Task<LotWriteOffRecoveryReply> GetWriteOffRecoveryScope(NpgsqlTransaction transaction, Guid actor,
        Guid? expectedEpoch, CancellationToken token)
    {
        await using var statement = Command(transaction,"""
            SELECT epoch, extract(epoch FROM pg_postmaster_start_time())::text, current_database()
            FROM inventory_stock_epoch;
            """);
        await using var row = await statement.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token) || row.GetGuid(0) == Guid.Empty
            || (expectedEpoch is { } expected && row.GetGuid(0) != expected))
            throw Failure(StatusCode.Aborted,"The warehouse database identity changed.");
        if (!row.GetString(2).StartsWith("kkm_lot_recovery_fixture_",StringComparison.Ordinal))
            throw Failure(StatusCode.Unimplemented,"The recovery endpoint is available only in the isolated fixture database pool.");
        var continuity = writeOffProcess + ":" + row.GetString(1);
        return new()
        {
            InventoryEpoch = row.GetGuid(0).ToString(), EmployeeId = actor.ToString(),
            UninterruptedInstance = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(continuity)))
        };
    }

    public async Task<LotWriteOffRecoveryReply> PostRecoverableLotWriteOffAsync(Guid actor, Guid epoch, string instance,
        Guid id, Guid warehouse, MovementLine[] lines, OrdinaryExpiryLotCode lot, byte[] request, CancellationToken token)
    {
        LotWriteOffRecoveryReply? scope = null;
        var applicationRejected = false;
        try
        {
            return await WriteAsync(async transaction =>
            {
                scope = await GetWriteOffRecoveryScope(transaction,actor,epoch,token);
                if (scope.UninterruptedInstance != instance)
                    throw Failure(StatusCode.Aborted,"The server or PostgreSQL was restarted. Do not retry an unconfirmed write-off.");
                scope.DocumentId = id.ToString();
                scope.ExactRequestSha256 = ByteString.CopyFrom(SHA256.HashData(request));
                lock (writeOffFence)
                    if (writeOffAttempts.Count >= MaxWriteOffAttempts || !writeOffAttempts.Add(id))
                        throw Failure(StatusCode.Aborted,"This exact write-off has already reached the server or the attempt fence is full.");
                // Verify immutable lot provenance in the same transaction and behind the same stock-write gate as the movement.
                await using var verify = Command(transaction,$$"""
                    SELECT {{OrdinaryLotBirthSql}}
                    FROM inventory_lot AS lot JOIN inventory_product AS p ON p.id = lot.product_id
                    WHERE lot.id = $1 AND lot.warehouse_id = $2 AND lot.product_id = $3
                        AND lot.egais_registration_id IS NULL
                        AND NOT EXISTS (SELECT 1 FROM inventory_marking_receipt_lot AS traced WHERE traced.lot_id = lot.id)
                        AND NOT ({{ExpiryEgaisSourceHoldSql}})
                        AND NOT p.requires_marking AND p.marking_group_id = 0
                        AND NOT p.requires_egais_mark AND NOT p.egais_alcohol AND p.alcohol_kind = '';
                    """,lot.LotId,warehouse,lines[0].Item.Product);
                if (await verify.ExecuteScalarAsync(token) is not Guid birth || OrdinaryExpiryLotCode.Create(epoch,birth,lot.LotId) != lot)
                    throw Failure(StatusCode.Aborted,"The selected lot identity no longer matches.");
                var response = await PostInTransactionAsync(transaction,actor,id,"write_off",request,null,null,
                    async current =>
                    {
                        try { await ApplyOrdinaryWriteOffAsync(current,id,warehouse,lines,token); }
                        catch (RpcException fault) when (fault.StatusCode is StatusCode.InvalidArgument
                            or StatusCode.NotFound or StatusCode.FailedPrecondition)
                        {
                            applicationRejected = true;
                            throw;
                        }
                    },token);

                await using var check = Command(transaction,"SELECT 1 FROM inventory_document WHERE reverses = $1;",id);
                scope.Outcome = await check.ExecuteScalarAsync(token) is null
                    ? LotWriteOffRecoveryOutcome.Posted : LotWriteOffRecoveryOutcome.Reversed;
                scope.Duplicate = response.Duplicate;
                return scope;
            },token);
        }
        catch (RpcException) when (applicationRejected && scope is not null)
        {
            // WriteAsync has already disposed the transaction without committing.
            scope.Outcome = LotWriteOffRecoveryOutcome.RejectedWithoutCommit;
            return scope;
        }
    }
}

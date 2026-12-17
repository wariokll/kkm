using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using Retail.Inventory.V1;

namespace Retail.BackOffice.Desktop;

internal sealed record LotWriteOffBinding(StockLot Lot,string InventoryEpoch,string Instance,string Code);

internal sealed record LotWriteOffRecoveryItem(string Origin,string Roles,byte[] Packet)
{
    internal const string Format = "lot-write-off-recovery-v1";

    internal (RecoverableLotWriteOffRequest Envelope,PostWriteOffRequest Body) Decode()
    {
        try
        {
            if (Packet is null || Packet.Length is < 1 or > 1500 || Origin is null || Origin.Length is 0 or > 400
                || Roles is null || Roles.Length is 0 or > 300)
                throw Invalid();
            var value = RecoverableLotWriteOffRequest.Parser.ParseFrom(Packet);
            var body = PostWriteOffRequest.Parser.ParseFrom(value.WriteOff);
            if (value.Format != Format || !IsUuid(value.InventoryEpoch) || !IsUuid(value.EmployeeId)
                || !IsInstance(value.UninterruptedInstance) || !IsUuid(body.DocumentId) || !IsUuid(body.WarehouseId)
                || body.Lines.Count != 1 || !IsUuid(body.Lines[0].ProductId) || body.Lines[0].LotId <= 0
                || !OrdinaryLotLabel.IsCodeFor(value.LotCode,body.Lines[0].LotId)
                || body.Lines[0].QuantityMilli is <= 0 or > 1_000_000_000_000L || string.IsNullOrWhiteSpace(body.Reason)
                || body.Reason.Length > 200 || body.Reason.Contains('\0')
                || !value.ToByteArray().AsSpan().SequenceEqual(Packet)
                || !body.ToByteArray().AsSpan().SequenceEqual(value.WriteOff.Span))
                throw Invalid();
            return (value,body);
        }
        catch (InvalidProtocolBufferException error) { throw new InvalidDataException("Invalid exact write-off recovery record.",error); }
    }

    private static InvalidDataException Invalid() => new("Invalid exact write-off recovery record.");
    internal static bool IsUuid(string text) => Guid.TryParseExact(text,"D",out var id) && id != Guid.Empty && id.ToString() == text;
    internal static bool IsInstance(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigitLower);
    internal bool Same(LotWriteOffRecoveryItem other) => Origin == other.Origin && Roles == other.Roles
        && Packet.AsSpan().SequenceEqual(other.Packet);
    internal ByteString Digest() => ByteString.CopyFrom(SHA256.HashData(Packet));
}

internal sealed partial class OfficeClient
{
    private string RecoveryOrigin => Endpoint.GetLeftPart(UriPartial.Authority);
    private string RecoveryRoles => string.Join(',',User.Roles.OrderBy(role => role,StringComparer.Ordinal));

    private async Task<LotWriteOffRecoveryReply> GetRecoveryScope(CallOptions call)
    {
        if (!Endpoint.IsLoopback) throw new InvalidDataException("This recovery mode is limited to loopback fixtures.");
        var current = await accounts.GetCurrentUserAsync(new(),call);
        if (current.Id != User.Id || !current.Roles.OrderBy(role => role,StringComparer.Ordinal)
            .SequenceEqual(User.Roles.OrderBy(role => role,StringComparer.Ordinal)) || !Rights.Clerk)
            throw new InvalidDataException("The original employee permissions are not present.");
        var scope = await StockApi.CheckLotWriteOffRecoveryAsync(new(),call);
        if (scope.EmployeeId != User.Id || !LotWriteOffRecoveryItem.IsUuid(scope.InventoryEpoch)
            || !LotWriteOffRecoveryItem.IsInstance(scope.UninterruptedInstance) || scope.DocumentId != ""
            || !scope.ExactRequestSha256.IsEmpty || scope.Outcome != LotWriteOffRecoveryOutcome.Unspecified)
            throw new InvalidDataException("The server did not verify recovery identity.");
        return scope;
    }

    internal async Task<LotWriteOffBinding> BindLotWriteOff(string warehouse,string product,StockLot selected,CallOptions call)
    {
        var before = await GetRecoveryScope(call);
        var snapshot = await StockApi.GetInventorySnapshotAsync(new()
            { WarehouseId = warehouse,ProductId = product },call);
        var lot = snapshot.Balance?.Lots.SingleOrDefault(x => x.LotId == selected.LotId);
        if (lot is null || !lot.Equals(selected) || lot.QuantityMilli <= 0 || snapshot.CacheEpoch != before.InventoryEpoch)
            throw new InvalidDataException("The selected lot changed; refresh the inventory list.");
        var date = DateOnly.FromDateTime(DateTime.UtcNow);
        var confirmed = await ReadOrdinaryLotLabelAsync(warehouse,warehouse,product,product,selected.LotId,date);
        var after = await GetRecoveryScope(call);
        if (after.InventoryEpoch != before.InventoryEpoch || after.UninterruptedInstance != before.UninterruptedInstance)
            throw new InvalidDataException("The warehouse database changed during selection.");
        return new(lot,before.InventoryEpoch,before.UninterruptedInstance,confirmed.Code);
    }

    internal async Task<LotWriteOffRecoveryItem> PrepareRecovery(LotWriteOffRequest reviewed,LotWriteOffBinding binding,CallOptions call)
    {
        var scope = await GetRecoveryScope(call);
        if (scope.InventoryEpoch != binding.InventoryEpoch || scope.UninterruptedInstance != binding.Instance
            || binding.Lot.LotId != reviewed.Target.LotId)
            throw new InvalidDataException("The warehouse database changed after selection.");
        var packet = new RecoverableLotWriteOffRequest
        {
            Format = LotWriteOffRecoveryItem.Format, InventoryEpoch = scope.InventoryEpoch,
            UninterruptedInstance = scope.UninterruptedInstance, EmployeeId = scope.EmployeeId,
            WriteOff = reviewed.ToProto().ToByteString(), LotCode = binding.Code
        };
        return new(RecoveryOrigin,RecoveryRoles,packet.ToByteArray());
    }

    internal async Task VerifyRecoveryScope(LotWriteOffRecoveryItem item,CallOptions call)
        => _ = await MatchScope(item,call);

    private async Task<LotWriteOffRecoveryReply> MatchScope(LotWriteOffRecoveryItem item,CallOptions call)
    {
        var (packet,_) = item.Decode();
        if (item.Origin != RecoveryOrigin || packet.EmployeeId != User.Id || item.Roles != RecoveryRoles || !Rights.Clerk)
            throw new InvalidDataException("The unresolved write-off belongs to a different recovery scope.");
        var scope = await GetRecoveryScope(call);
        if (scope.InventoryEpoch != packet.InventoryEpoch)
            throw new InvalidDataException("The unresolved write-off belongs to a different warehouse database.");
        return scope;
    }

    internal async Task<LotWriteOffRecoveryReply> ReconcileRecovery(LotWriteOffRecoveryItem item,CallOptions call)
    {
        var scope = await MatchScope(item,call);
        var (_,body) = item.Decode();
        var digest = item.Digest();
        var result = await StockApi.CheckLotWriteOffRecoveryAsync(new()
        {
            ExpectedInventoryEpoch = scope.InventoryEpoch, DocumentId = body.DocumentId, ExactRequestSha256 = digest
        },call);
        ValidateRecoveryResponse(result,scope.InventoryEpoch,body.DocumentId,digest);
        if (result.Outcome is not (LotWriteOffRecoveryOutcome.Missing or LotWriteOffRecoveryOutcome.Posted
            or LotWriteOffRecoveryOutcome.Reversed or LotWriteOffRecoveryOutcome.Conflict))
            throw new InvalidDataException("The server did not confirm the reconciliation result.");
        return result;
    }

    internal async Task<LotWriteOffRecoveryReply> SendRecovery(LotWriteOffRecoveryItem item,CallOptions call)
    {
        var scope = await MatchScope(item,call);
        var (packet,body) = item.Decode();
        if (scope.UninterruptedInstance != packet.UninterruptedInstance)
            throw new InvalidDataException("The server restarted; an unknown outcome must not be sent again.");
        var result = await StockApi.PostRecoverableLotWriteOffAsync(packet,call);
        ValidateRecoveryResponse(result,scope.InventoryEpoch,body.DocumentId,item.Digest());
        if (result.UninterruptedInstance != packet.UninterruptedInstance
            || result.Outcome is not (LotWriteOffRecoveryOutcome.Posted or LotWriteOffRecoveryOutcome.Reversed
            or LotWriteOffRecoveryOutcome.RejectedWithoutCommit))
            throw new InvalidDataException("The server did not confirm the exact write-off.");
        return result;
    }

    private void ValidateRecoveryResponse(LotWriteOffRecoveryReply result,string epoch,string documentId,ByteString digest)
    {
        if (result.InventoryEpoch != epoch || result.EmployeeId != User.Id || result.DocumentId != documentId
            || result.ExactRequestSha256 != digest || !LotWriteOffRecoveryItem.IsInstance(result.UninterruptedInstance))
            throw new InvalidDataException("The server result does not match the exact write-off.");
    }
}

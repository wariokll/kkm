using System.Buffers.Binary;
using System.Security.Cryptography;
using Google.Protobuf;
using Retail.Inventory.V1;

namespace Retail.Sync;

internal static class SyncChecksum
{
    public const string ReceiptHeader = "retail-receipt-sha256-bin";

    public static ByteString Stock(SyncStockRequest request, SyncStockReply page)
    {
        if (!page.ChecksumSha256.IsEmpty)
        {
            page = page.Clone();
            page.ChecksumSha256 = ByteString.Empty;
        }
        return Digest("retail.sync.stock.v1\0"u8, request.ToByteArray(), page.ToByteArray());
    }

    public static ByteString Catalog(SyncCatalogRequest request, SyncCatalogReply page)
    {
        if (!page.ChecksumSha256.IsEmpty)
        {
            page = page.Clone();
            page.ChecksumSha256 = ByteString.Empty;
        }
        return Digest("retail.sync.catalog.v1\0"u8, request.ToByteArray(), page.ToByteArray());
    }

    public static ByteString ReceiptAcknowledgement(ReadOnlySpan<byte> receiptChecksum, SubmitRegisterSaleReply reply)
    {
        if (!reply.ChecksumSha256.IsEmpty)
        {
            reply = reply.Clone();
            reply.ChecksumSha256 = ByteString.Empty;
        }
        return Digest("retail.sync.receipt-ack.v1\0"u8, receiptChecksum, reply.ToByteArray());
    }

    public static bool MatchesReceipt(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> checksum) =>
        checksum.Length == SHA256.HashSizeInBytes && CryptographicOperations.FixedTimeEquals(SHA256.HashData(payload), checksum);

    private static ByteString Digest(ReadOnlySpan<byte> purpose, ReadOnlySpan<byte> request, ReadOnlySpan<byte> response)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(purpose);
        AppendFrame(hash, request);
        AppendFrame(hash, response);
        return ByteString.CopyFrom(hash.GetHashAndReset());
    }

    private static void AppendFrame(IncrementalHash hash, ReadOnlySpan<byte> data)
    {
        Span<byte> size = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(size, data.Length);
        hash.AppendData(size);
        hash.AppendData(data);
    }
}

using System.Security.Cryptography;

namespace Retail.Sync;

internal static class RegisterReceiptSignature
{
    public const string KeyHeader = "x-retail-receipt-key";
    public const string SignatureHeader = "x-retail-receipt-signature-bin";

    public static byte[] Digest(Guid keyId, bool isReturn, ReadOnlySpan<byte> payload)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(isReturn ? "retail-register-return-v1\0"u8 : "retail-register-sale-v1\0"u8);
        Span<byte> id = stackalloc byte[16];
        keyId.TryWriteBytes(id);
        hash.AppendData(id);
        hash.AppendData(payload);
        return hash.GetHashAndReset();
    }
}

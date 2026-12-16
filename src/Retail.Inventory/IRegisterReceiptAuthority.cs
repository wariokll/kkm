namespace Retail.Inventory;

public interface IRegisterReceiptAuthority
{
    public const string RegisterClaim = "retail:register-id";

    Task<Guid?> FindAuthorAsync(Guid register, Guid keyId, byte[] digest, byte[] signature, CancellationToken token);
}

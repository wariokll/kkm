using Retail.Inventory.V1;

namespace Retail.Inventory;

public sealed record EgaisSaleDestination(string Participant, DateTime LocalTime);

public sealed record EgaisSaleTransportReply(EgaisSaleChequeStatus Status, string ResultCode, string VerificationUrl = "",
    string Signature = "");

public interface IEgaisSaleTransport
{
    Task<EgaisSaleDestination> ResolveAsync(string connection, CancellationToken token);
    EgaisSaleDestination ResolveCancellation(string connection);
    Task<EgaisSaleTransportReply> SendAsync(string connection, Guid reservation, byte[] document);
    EgaisSaleTransportReply ReadRetainedReply(byte[] payload);
}

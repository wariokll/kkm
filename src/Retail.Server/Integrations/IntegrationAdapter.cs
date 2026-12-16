namespace Retail.Server.Integrations;

internal enum IntegrationOutcome
{
    Succeeded,
    Rejected,
    Retry,
    NeedsReview
}

internal sealed record AdapterRequest(Guid Id, string Operation, DateOnly BusinessDate, int Attempt,
    bool PreviousAttemptInterrupted, ReadOnlyMemory<byte> Payload, ReadOnlyMemory<byte> Configuration, string? Secret);

internal sealed record AdapterResult(IntegrationOutcome Outcome, string Code, ReadOnlyMemory<byte> Payload = default);

internal interface IIntegrationAdapter
{
    string Name { get; }
    bool Supports(string operation);

    // The operation ID is stable across retries. Reconcile uncertain prior attempts before repeating side effects.
    Task<AdapterResult> ExecuteAsync(AdapterRequest request, CancellationToken token);
}

internal interface IIntegrationSecrets
{
    string? Get(string reference);
}

internal sealed class ConfigurationIntegrationSecrets(IConfiguration configuration) : IIntegrationSecrets
{
    public string? Get(string reference) => configuration[$"Integrations:Secrets:{reference}"] is { Length: > 0 } value ? value : null;
}

internal sealed class ExchangeEmulator : IIntegrationAdapter
{
    public string Name => "emulator";

    public bool Supports(string operation) => operation is "echo" or "recover" or "reconcile" or "reject" or "check-secret";

    public async Task<AdapterResult> ExecuteAsync(AdapterRequest request, CancellationToken token)
    {
        switch (request.Operation)
        {
            case "reject":
                return new AdapterResult(IntegrationOutcome.Rejected, "emulator-rejected");
            case "recover" when request.Attempt == 1:
                // Leave a window for the process-restart check as well as a deterministic transient error.
                await Task.Delay(TimeSpan.FromSeconds(2), token);
                return new AdapterResult(IntegrationOutcome.Retry, "emulator-unavailable");
            case "reconcile" when request.Attempt == 1:
                throw new TimeoutException();
            case "reconcile" when !request.PreviousAttemptInterrupted:
                return new AdapterResult(IntegrationOutcome.NeedsReview, "reconciliation-required");
            case "reconcile" when request.Attempt == 2:
                return new AdapterResult(IntegrationOutcome.Retry, "emulator-unavailable");
            case "check-secret" when request.Secret is null:
                return new AdapterResult(IntegrationOutcome.NeedsReview, "secret-unavailable");
            case "check-secret":
                return new AdapterResult(IntegrationOutcome.Succeeded, "secret-available");
            default:
                return new AdapterResult(IntegrationOutcome.Succeeded,
                    request.PreviousAttemptInterrupted ? "emulator-reconciled" : "emulator-accepted", request.Payload);
        }
    }
}

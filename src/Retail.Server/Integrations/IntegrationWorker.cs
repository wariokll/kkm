using Npgsql;

namespace Retail.Server.Integrations;

internal sealed class IntegrationWorker(IntegrationStore store, IEnumerable<IIntegrationAdapter> adapters,
    IIntegrationSecrets secrets, ILogger<IntegrationWorker> logger) : BackgroundService
{
    private readonly Dictionary<string, IIntegrationAdapter> _adapters = adapters.ToDictionary(adapter => adapter.Name);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var plugins = _adapters.Keys.ToArray();
        if (plugins.Length == 0)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var delivery = await store.ClaimAsync(plugins, stoppingToken);
                if (delivery is not null)
                {
                    await ExecuteDeliveryAsync(delivery, stoppingToken);
                    continue;
                }
            }
            catch (Exception problem) when (problem is NpgsqlException { IsTransient: true } or TimeoutException)
            {
                logger.LogWarning("The integration exchange database is temporarily unavailable.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), stoppingToken);
        }
    }

    private async Task ExecuteDeliveryAsync(IntegrationDelivery delivery, CancellationToken stoppingToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var adapter = _adapters[delivery.Adapter];
        AdapterResult result;
        var uncertain = false;
        try
        {
            var secret = delivery.SecretReference.Length == 0 ? null : secrets.Get(delivery.SecretReference);
            if (delivery.SecretReference.Length != 0 && secret is null)
            {
                result = new AdapterResult(IntegrationOutcome.NeedsReview, "secret-unavailable");
            }
            else if (!adapter.Supports(delivery.Operation))
            {
                result = new AdapterResult(IntegrationOutcome.NeedsReview, "operation-unavailable");
            }
            else
            {
                var operation = new AdapterRequest(delivery.Id, delivery.Operation, delivery.BusinessDate, delivery.Attempt,
                    delivery.Reconcile, delivery.Payload, delivery.Configuration, secret);
                result = await adapter.ExecuteAsync(operation, limit.Token).WaitAsync(limit.Token);
                if (!IntegrationService.IsCode(result.Code) || result.Payload.Length > 32_768)
                {
                    result = new AdapterResult(IntegrationOutcome.NeedsReview, "invalid-adapter-result");
                }
            }
        }
        catch (Exception problem) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning("Integration operation {OperationId} has an uncertain outcome ({ErrorType}).",
                delivery.Id, problem.GetType().Name);
            uncertain = true;
            result = new AdapterResult(IntegrationOutcome.Retry, "adapter-outcome-unknown");
        }

        stoppingToken.ThrowIfCancellationRequested();
        await store.FinishAsync(delivery, result, uncertain, stoppingToken);
    }
}

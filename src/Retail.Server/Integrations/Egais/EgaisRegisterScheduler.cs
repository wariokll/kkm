using System.Xml;
using Npgsql;

namespace Retail.Server.Integrations.Egais;

internal sealed class EgaisRegisterScheduler(UtmConnections sources, EgaisInboxStore store, UtmInboxAdapter adapter,
    ILogger<EgaisRegisterScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var sourceKeys = sources.All.Select(source => source.Name + ":" + source.ParticipantId).ToArray();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var due = await store.ListDueSchedulesAsync(sourceKeys, stoppingToken);
                foreach (var name in due)
                {
                    if (sources.Find(name) is { } source)
                    {
                        await store.StartDueScheduleAsync(source, stoppingToken);
                    }
                }

                var poll = await store.ClaimRegisterPollAsync(sourceKeys, stoppingToken);
                if (poll is not null && sources.Find(poll.Connection) is { } target)
                {
                    await CollectReplyAsync(target, poll, stoppingToken);
                }
            }
            catch (Exception problem) when (problem is NpgsqlException { IsTransient: true } or TimeoutException)
            {
                logger.LogWarning("The EGAIS schedule database is temporarily unavailable.");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }

    private async Task CollectReplyAsync(UtmConnection source, RegisterPoll poll, CancellationToken stoppingToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var page = await adapter.PollRegisterAsync(source, poll, limit.Token);
            await store.FinishRegisterPollAsync(poll, page, stoppingToken);
        }
        catch (Exception problem) when (!stoppingToken.IsCancellationRequested
            && problem is (HttpRequestException or IOException or InvalidDataException or XmlException or OperationCanceledException))
        {
            logger.LogWarning("EGAIS register query {QueryId} could not check its inbox page ({ErrorType}).",
                poll.QueryId, problem.GetType().Name);
            // The claim expires on its own. The same offset is safe to read again.
        }
    }
}

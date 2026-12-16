// Only the total budget of multi-step acceptance fixtures is configurable.
// Production clients' deadlines and the scan latency target are not affected.
internal static class ScenarioBudget
{
    internal static CancellationTokenSource Start(int seconds)
    {
        var setting = Environment.GetEnvironmentVariable("RETAIL_TEST_TIMEOUT_FACTOR");
        if (string.IsNullOrEmpty(setting))
        {
            return new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        }
        if (!int.TryParse(setting, out var factor) || factor is < 1 or > 4)
        {
            throw new ArgumentOutOfRangeException(nameof(setting), "RETAIL_TEST_TIMEOUT_FACTOR must be 1..4.");
        }
        return new CancellationTokenSource(TimeSpan.FromSeconds(seconds * factor));
    }
}

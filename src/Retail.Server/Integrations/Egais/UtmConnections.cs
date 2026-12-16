namespace Retail.Server.Integrations.Egais;

internal sealed record UtmConnection(string Name, Uri BaseAddress, string ParticipantId, TimeZoneInfo RegisterTimeZone);

internal sealed class UtmConnections
{
    private readonly Dictionary<string, UtmConnection> _connections = new(StringComparer.Ordinal);

    public UtmConnections(IConfiguration configuration)
    {
        foreach (var section in configuration.GetSection("Integrations:Utm").GetChildren())
        {
            var participant = section["ParticipantId"];
            if (!IntegrationService.IsCode(section.Key) || participant is null || !IsParticipantId(participant)
                || !Uri.TryCreate(section["Address"], UriKind.Absolute, out var address)
                || address.Scheme is not ("http" or "https") || address.AbsolutePath != "/" || address.UserInfo.Length != 0
                || address.Query.Length != 0 || address.Fragment.Length != 0 || address.Host.Length == 0)
            {
                throw new InvalidOperationException("Set a base UTM address and a participant ID for each named connection.");
            }

            var zone = TimeZoneInfo.FindSystemTimeZoneById(section["RegisterTimeZone"] ?? "Europe/Moscow");
            _connections.Add(section.Key, new UtmConnection(section.Key, address, participant, zone));
        }
    }

    public bool HasConnections => _connections.Count != 0;
    public IEnumerable<UtmConnection> All => _connections.Values;

    public UtmConnection? Find(string name) => _connections.GetValueOrDefault(name);

    internal static bool IsParticipantId(string value) => value.Length is >= 6 and <= 20 && value.All(char.IsAsciiDigit);
}

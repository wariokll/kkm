using System.Net.Http.Headers;

namespace Retail.Server.Integrations.Marking;

internal sealed class GisMtConnection(IConfiguration configuration, IHttpClientFactory clients)
{
    private readonly Uri? _origin = ReadOrigin(configuration);
    public string Inn { get; } = configuration["Integrations:GisMt:ParticipantInn"] ?? "";
    public string ReceiptSecretReference { get; } = configuration["Integrations:GisMt:ReceiptSecretReference"] ?? "";
    public bool Available => _origin is not null && Inn.Length is 10 or 12 && Inn.All(char.IsAsciiDigit);

    public HttpClient CreateClient() => clients.CreateClient(GisMtWriteOffAdapter.AdapterName);

    public HttpRequestMessage Authorized(HttpMethod method, string path, string secret)
    {
        var message = new HttpRequestMessage(method, new Uri(_origin!, path));
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        return message;
    }

    public static string? Group(int group) => group switch
    {
        8 => "milk",
        13 => "water",
        _ => null
    };

    private static Uri? ReadOrigin(IConfiguration configuration) =>
        Uri.TryCreate(configuration["Integrations:GisMt:BaseUrl"], UriKind.Absolute, out var address)
            && address.AbsolutePath == "/" && address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0
            && (address.Scheme == "https" || address.Scheme == "http" && address.IsLoopback
                && configuration.GetValue("Integrations:EnableEmulator", false)) ? address : null;
}

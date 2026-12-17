using System.Globalization;
using System.Text;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Integrations.V1;

namespace Retail.BackOffice;

internal static class ExchangeQueueExport
{
    private const int Page = 200;
    private const int Maximum = 10_000;

    public static async Task<int> RunAsync(string[] args, CancellationToken token)
    {
        try
        {
            if (args.Length is < 5 or > 8 || !Uri.TryCreate(args[1], UriKind.Absolute, out var endpoint) ||
                endpoint.Scheme != "https" && !(endpoint.Scheme == "http" && endpoint.IsLoopback) ||
                endpoint.UserInfo != "" || endpoint.Query != "" || endpoint.Fragment != "" || endpoint.AbsolutePath != "/")
                throw new InvalidDataException();
            var target = Path.GetFullPath(args[4]);
            if (File.Exists(target) || Directory.Exists(target)) throw new IOException();
            var request = new ListIntegrationOperationsRequest
            {
                FromDate = args[2], ThroughDate = args[3], Adapter = Filter(5), Operation = Filter(6), PageSize = Page
            };
            var status = Filter(7);
            if (status.Length > 0) request.Statuses.Add(status switch
            {
                "queued" => ExchangeStatus.Queued,
                "running" => ExchangeStatus.Running,
                "needs-review" => ExchangeStatus.NeedsReview,
                "succeeded" => ExchangeStatus.Succeeded,
                "rejected" => ExchangeStatus.Rejected,
                _ => throw new InvalidDataException()
            });
            using var channel = GrpcChannel.ForAddress(endpoint,
                new GrpcChannelOptions { HttpHandler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false } });

            var savedToken = Environment.GetEnvironmentVariable("RetailExchange__Token");
            var ownedSession = string.IsNullOrEmpty(savedToken);
            var metadata = new Metadata();
            if (ownedSession)
            {
                var login = await new Accounts.AccountsClient(channel).LoginAsync(new LoginRequest
                {
                    Login = Program.Setting("RetailExchange__Login"), Password = Program.Setting("RetailExchange__Password")
                }, deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: token);
                savedToken = login.Token;
            }
            if (string.IsNullOrWhiteSpace(savedToken) || savedToken.Any(c => c is <= ' ' or > '~'))
                throw new InvalidDataException();
            metadata.Add("authorization", "Bearer " + savedToken);
            try
            {
                var rows = new List<IntegrationQueueEntry>();
                var api = new IntegrationExchange.IntegrationExchangeClient(channel);
                do
                {
                    var reply = await api.ListOperationsAsync(request, headers: metadata, deadline: DateTime.UtcNow.AddSeconds(15),
                        cancellationToken: token);
                    if (rows.Count + reply.Entries.Count > Maximum || reply.Entries.Count > Page ||
                        request.SnapshotUtc.Length > 0 &&
                        (reply.SnapshotUtc != request.SnapshotUtc || reply.SnapshotMaxPosition != request.SnapshotMaxPosition))
                        throw new InvalidDataException();
                    var key = request.AfterPosition;
                    foreach (var row in reply.Entries)
                    {
                        if (row.EnqueuePosition <= key || row.EnqueuePosition > reply.SnapshotMaxPosition)
                            throw new InvalidDataException();
                        key = row.EnqueuePosition;
                    }
                    if (reply.NextAfterPosition > 0 && (reply.Entries.Count == 0 || reply.NextAfterPosition != key))
                        throw new InvalidDataException();
                    rows.AddRange(reply.Entries);
                    request.AfterPosition = reply.NextAfterPosition;
                    request.SnapshotUtc = reply.SnapshotUtc;
                    request.SnapshotMaxPosition = reply.SnapshotMaxPosition;
                } while (request.AfterPosition != 0);

                token.ThrowIfCancellationRequested();
                Save(target, rows, request.SnapshotUtc);
                Console.WriteLine($"Выгружено операций: {rows.Count}. Статусы наблюдались при чтении страниц.");
                return 0;
            }
            finally
            {
                if (ownedSession)
                {
                    try { await new Accounts.AccountsClient(channel).LogoutAsync(new LogoutRequest(), headers: metadata,
                        deadline: DateTime.UtcNow.AddSeconds(5)); }
                    catch (RpcException) { Console.Error.WriteLine("Не удалось подтвердить выход из сеанса."); }
                }
            }

            string Filter(int at) => args.Length <= at || args[at] == "-" ? "" : args[at];
        }
        catch (RpcException problem)
        {
            Console.Error.WriteLine($"Очередь не выгружена: gRPC {problem.StatusCode}.");
        }
        catch (OperationCanceledException) { Console.Error.WriteLine("Выгрузка очереди прервана."); }
        catch (Exception problem) when (problem is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Очередь не выгружена. Проверьте параметры, вход, лимит 10 000 строк и новый путь CSV.");
        }
        return 2;
    }

    private static void Save(string output, IReadOnlyCollection<IntegrationQueueEntry> rows, string cutoff)
    {
        var temp = Path.Combine(Path.GetDirectoryName(output)!, $".retail-queue-{Guid.NewGuid():N}.csv");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var created = false;
        try
        {
            using (var file = new FileStream(temp, options))
            {
                created = true;
                using var writer = new StreamWriter(file, new UTF8Encoding(true));
                writer.WriteLine("Граница очереди UTC;Позиция;Поставлено UTC;UUID операции;Адаптер;Операция;Рабочая дата;Статус при чтении;Попытки;Код");
                foreach (var row in rows)
                    writer.WriteLine(string.Join(';', new[] { cutoff, row.EnqueuePosition.ToString(CultureInfo.InvariantCulture),
                        row.EnqueuedAtUtc, row.Id, row.Adapter, row.Operation, row.BusinessDate, Status(row.Status),
                        row.Attempts.ToString(CultureInfo.InvariantCulture), row.Code }.Select(Csv)));
                writer.Flush();
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, output, overwrite: false);
        }
        finally { if (created) File.Delete(temp); }
    }

    private static string Status(ExchangeStatus status) => status switch
    {
        ExchangeStatus.Queued => "queued", ExchangeStatus.Running => "running",
        ExchangeStatus.NeedsReview => "needs-review", ExchangeStatus.Succeeded => "succeeded",
        ExchangeStatus.Rejected => "rejected", _ => "unknown"
    };

    internal static string Csv(string text)
    {
        if (text.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@' ||
            (text.Length > 0 && text[0] is '\t' or '\r' or '\n'))
            text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}

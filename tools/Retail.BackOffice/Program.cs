using System.Globalization;
using System.Text.Json;
using Grpc.Core;
using Microsoft.VisualBasic.FileIO;
using Npgsql;

namespace Retail.BackOffice;

internal static class Program
{
    internal static string Setting(string key) =>
        Environment.GetEnvironmentVariable(key) is { Length: > 0 } value ? value :
            throw new InvalidDataException($"Задайте {key}.");

    private static async Task<int> Main(string[] args)
    {
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
        try
        {
            if (args.FirstOrDefault() == "exchange-queue") return await ExchangeQueueExport.RunAsync(args, cancel.Token);
            if (args is ["pilot-actual", var day, var zone, var mapping, var actual])
                return await PilotActual.RunAsync(day, zone, mapping, actual, cancel.Token);
            if (args is ["namespace"]) { Console.WriteLine(Guid.CreateVersion7()); return 0; }
            if (args is ["replay-stock", _] or ["replay-stock", _, _])
            {
                var filter = args.Length == 3 ? Guid.ParseExact(args[2], "D") : (Guid?)null;
                if (filter == Guid.Empty) throw new InvalidDataException("Укажите UUID склада.");
                return await StockReplay.RunAsync(args[1],filter,cancel.Token);
            }
            if (args is ["report", var start, var end, var output])
            {
                var from = DateOnly.ParseExact(start, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                var through = DateOnly.ParseExact(end, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (from > through || through == DateOnly.MaxValue) throw new InvalidDataException("Проверьте период.");
                return await Reports.WriteAsync(from, through, output, cancel.Token);
            }

            OpeningPackage package;
            if (args is ["convert" or "quality-csv" or "deduplicate-csv", var source, var ns, var warehouse, var csv, _])
                package = OpeningPackage.FromCsv(csv, Guid.Parse(ns), source, Guid.Parse(warehouse));
            else if (args is ["check", _] or ["import" or "verify" or "rollback-plan", _, _]
                or ["reconcile", _, _, _] or ["rollback", _, _, "--apply"] or ["quality" or "deduplicate", _, _])
                package = JsonSerializer.Deserialize<OpeningPackage>(File.ReadAllBytes(args[1]), OpeningPackage.Json)
                    ?? throw new InvalidDataException("Пустой пакет.");
            else
            {
                Console.Error.WriteLine("""
                    namespace
                    convert SOURCE NAMESPACE_UUID WAREHOUSE_UUID input.csv package.json
                    check package.json
                    quality package.json NEW_DIRECTORY
                    quality-csv SOURCE NAMESPACE_UUID WAREHOUSE_UUID input.csv NEW_DIRECTORY
                    deduplicate package.json clean-package.json
                    deduplicate-csv SOURCE NAMESPACE_UUID WAREHOUSE_UUID input.csv clean-package.json
                    import|verify|rollback-plan package.json SERVER
                    reconcile package.json SERVER NEW_DIRECTORY
                    rollback package.json SERVER --apply
                    report YYYY-MM-DD YYYY-MM-DD NEW_DIRECTORY
                    replay-stock NEW_DIRECTORY [WAREHOUSE_UUID]
                    exchange-queue SERVER YYYY-MM-DD YYYY-MM-DD NEW.csv [ADAPTER|-] [OPERATION|-] [STATUS|-]
                    pilot-actual YYYY-MM-DD IANA_TIME_ZONE mapping.json NEW_DIRECTORY
                    """);
                return 1;
            }

            if (args[0] is "quality" or "quality-csv") return OpeningQuality.Write(package, args[^1]);
            var deduplicate = args[0] is "deduplicate" or "deduplicate-csv";
            var exactCopies = 0;
            if (deduplicate) package = OpeningQuality.RemoveExactCopies(package, out exactCopies);
            var errors = package.Errors().ToList();
            foreach (var error in errors) Console.Error.WriteLine(error);
            if (errors.Count != 0) return 2;
            Console.WriteLine($"Проверено партий: {package.Lots.Length}, без штрихкода: {package.Lots.Count(l => l.Barcode == "")}, " +
                $"стоимость до округления: {package.Lots.Sum(l => l.QuantityMilli * (decimal)l.UnitCostKopecks / 100000m)} руб.");
            if (args[0] == "convert")
            {
                using var outputFile = new FileStream(args[5], FileMode.CreateNew);
                JsonSerializer.Serialize(outputFile, package, OpeningPackage.Json);
            }
            if (deduplicate)
            {
                using var outputFile = new FileStream(args[^1], FileMode.CreateNew);
                JsonSerializer.Serialize(outputFile, package, OpeningPackage.Json);
                Console.WriteLine($"Точных копий строк удалено: {exactCopies}. Порядок партий сохранён.");
            }
            if (deduplicate || args[0] is "check" or "convert") return 0;
            return await OpeningImport.ExecuteAsync(new Uri(args[2], UriKind.Absolute), package, args[0], cancel.Token, args[0] == "reconcile" ? args[3] : null);
        }
        catch (RpcException e) { Console.Error.WriteLine($"gRPC {e.StatusCode}: {e.Status.Detail}"); }
        catch (PostgresException e) { Console.Error.WriteLine($"PostgreSQL: {e.SqlState} {e.MessageText}"); }
        catch (NpgsqlException) { Console.Error.WriteLine("Не удалось прочитать БД. Проверьте подключение и доступ."); }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine(args.FirstOrDefault() == "replay-stock" ? "Воспроизведение прервано, БД не изменялась."
                : "Прервано. Проверьте уже проведённые партии.");
        }
        catch (Exception e) when (e is IOException or InvalidDataException or FormatException or JsonException or
            ArgumentException or MalformedLineException or OverflowException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(e.Message);
        }
        return 2;
    }
}

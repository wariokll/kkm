using System.Text.Json;
using System.Text.Json.Serialization;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Retail.Inventory.V1;

namespace Retail.Provision;

internal record SiteEntity(Guid Id, string Key, string Name);

internal record SitePlan(int Version, string Server, string Source, SiteEntity Organization,
    SiteEntity Store, SiteEntity Warehouse, string RegisterMode)
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal Uri Validate()
    {
        if (Version != 1 || RegisterMode != "emulator")
            throw new InvalidDataException("Версия плана должна быть 1, режим кассы — emulator.");
        if (!Uri.TryCreate(Server, UriKind.Absolute, out var address) ||
            !(address.Scheme == "https" || address.Scheme == "http" && address.IsLoopback) ||
            address.UserInfo.Length != 0 || address.AbsolutePath != "/" ||
            address.Fragment.Length != 0 || address.Query.Length != 0)
            throw new InvalidDataException("Укажите корневой адрес HTTPS или локальный HTTP.");
        Check(Source, 80, "source");
        var ids = new HashSet<Guid>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in new[] { Organization, Store, Warehouse })
        {
            if (item is null || item.Id.Version != 7 || !ids.Add(item.Id))
                throw new InvalidDataException("У организации, магазина и склада должны быть разные UUIDv7.");
            Check(item.Key, 160, "key");
            Check(item.Name, 200, "name");
            if (!keys.Add(item.Key))
                throw new InvalidDataException("Ключи строк должны отличаться.");
        }
        return address;
    }

    private static void Check(string? value, int length, string field)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > length ||
            value != value.Trim() || value.Any(char.IsControl))
            throw new InvalidDataException($"Недопустимое поле {field}.");
    }

    internal static SitePlan Sample(string server) =>
        new(1, server, "retail-setup-" + Guid.NewGuid().ToString("N"),
            new(Guid.CreateVersion7(), "org", "Учебная организация"),
            new(Guid.CreateVersion7(), "store", "Учебный магазин"),
            new(Guid.CreateVersion7(), "warehouse", "Учебный склад"), "emulator");
}

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args is ["--new", var server, var destination])
            {
                var skeleton = SitePlan.Sample(server);
                skeleton.Validate();
                using var output = new FileStream(destination, FileMode.CreateNew);
                JsonSerializer.Serialize(output, skeleton, SitePlan.Json);
                return 0;
            }

            if (args is not ["--check" or "--apply", _])
            {
                Console.Error.WriteLine("Использование: --new URL файл.json | --check файл.json | --apply файл.json");
                return 1;
            }

            using var input = File.OpenRead(args[1]);
            if (input.Length is <= 0 or > 32768)
                throw new InvalidDataException("Размер плана должен быть от 1 до 32 768 байт.");
            var plan = JsonSerializer.Deserialize<SitePlan>(input, SitePlan.Json)
                ?? throw new InvalidDataException("Пустой план.");
            var address = plan.Validate();
            if (args[0] == "--check")
            {
                Console.WriteLine("План проверен без соединения и без изменений: организация → магазин → склад; касса-эмулятор.");
                return 0;
            }

            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; limit.Cancel(); };
            return await ApplyAsync(plan, address, limit.Token);
        }
        catch (RpcException ex)
        {
            Console.Error.WriteLine($"Сервер отклонил запрос: {ex.StatusCode}. Используйте тот же план для безопасного повтора.");
        }
        catch (JsonException)
        {
            Console.Error.WriteLine("Неверный формат плана или в нём есть неподдерживаемые поля.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or
            UnauthorizedAccessException or OperationCanceledException or HttpRequestException)
        {
            Console.Error.WriteLine(ex is InvalidDataException ? ex.Message : $"Настройка не завершена: {ex.GetType().Name}.");
        }
        return 2;
    }

    private static string Credential(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value :
            throw new InvalidDataException($"Задайте {name} вне файла плана.");

    private static async Task<int> ApplyAsync(SitePlan plan, Uri address, CancellationToken token)
    {
        // Never forward credentials through a proxy or allow a redirect to
        // travel to a different server. TLS validation remains enabled.
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        using var channel = GrpcChannel.ForAddress(address, new GrpcChannelOptions { HttpHandler = handler });
        var accounts = new Accounts.AccountsClient(channel);
        var session = await accounts.LoginAsync(new()
        {
            Login = Credential("RetailSetup__Login"), Password = Credential("RetailSetup__Password")
        }, cancellationToken: token);
        var headers = new Metadata { { "authorization", "Bearer " + session.Token } };
        try
        {
            if (!session.User.Roles.Contains("admin"))
                throw new InvalidDataException("Применять план может только администратор.");

            var api = new Stock.StockClient(channel);
            // Read all three dictionaries before the first write. Compare both
            // the id and the source key so conflicts never become silent edits.
            var orgs = await api.ListOrganizationsAsync(new(), headers, cancellationToken: token);
            var stores = await api.ListStoresAsync(new(), headers, cancellationToken: token);
            var warehouses = await api.ListWarehousesAsync(new(), headers, cancellationToken: token);

            var org = plan.Organization;
            var store = plan.Store;
            var warehouse = plan.Warehouse;
            var orgId = org.Id.ToString();
            var storeId = store.Id.ToString();
            var warehouseId = warehouse.Id.ToString();

            CheckExisting(org, plan.Source, "", orgs.Organizations.Select(o => (o.Id, o.Name, o.SourceSystem, o.SourceId, "")));
            CheckExisting(store, plan.Source, orgId, stores.Stores.Select(o => (o.Id, o.Name, o.SourceSystem, o.SourceId, o.OrganizationId)));
            CheckExisting(warehouse, plan.Source, storeId, warehouses.Warehouses.Select(o => (o.Id, o.Name, o.SourceSystem, o.SourceId, o.StoreId)));

            var orgResult = await api.AddOrganizationAsync(new()
            {
                Id = orgId, Name = org.Name, SourceId = org.Key, SourceSystem = plan.Source
            }, headers, cancellationToken: token);
            var storeResult = await api.AddStoreAsync(new()
            {
                Id = storeId, Name = store.Name, SourceId = store.Key, SourceSystem = plan.Source, OrganizationId = orgId
            }, headers, cancellationToken: token);
            var whResult = await api.AddWarehouseAsync(new()
            {
                Id = warehouseId, Name = warehouse.Name, SourceId = warehouse.Key, SourceSystem = plan.Source, StoreId = storeId
            }, headers, cancellationToken: token);

            var stock = await api.SyncStockAsync(new() { WarehouseId = warehouseId, PageSize = 1 },
                headers, cancellationToken: token);
            if (stock.ResetRequired || string.IsNullOrEmpty(stock.CacheEpoch))
                throw new InvalidDataException("Топология записана, но не подтверждена начальная выдача остатков.");
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                organizationId = orgId, storeId, warehouseId, cacheEpoch = stock.CacheEpoch,
                created = new[] { orgResult.Duplicate, storeResult.Duplicate, whResult.Duplicate }.Count(value => !value),
                registerDriver = "emulator"
            }, SitePlan.Json));
            return 0;
        }
        finally
        {
            try
            {
                await accounts.LogoutAsync(new(), headers, deadline: DateTime.UtcNow.AddSeconds(3));
            }
            catch (RpcException)
            {
                Console.Error.WriteLine("Не удалось закрыть сессию настройки.");
            }
        }
    }

    private static void CheckExisting(SiteEntity entity, string source, string parent,
        IEnumerable<(string Id, string Name, string Source, string Key, string Parent)> records)
    {
        var id = entity.Id.ToString();
        foreach (var row in records.Where(row => row.Id == id || row.Source == source && row.Key == entity.Key))
        {
            if (row.Id != id || row.Name != entity.Name || row.Source != source ||
                row.Key != entity.Key || row.Parent != parent)
                throw new InvalidDataException("Указанный UUID или ключ источника уже используется с другими реквизитами.");
        }
    }
}

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Retail.Inventory;

public static class InventoryEndpoints
{
    public static IServiceCollection AddInventory(this IServiceCollection services) =>
        services.AddSingleton<PostgresEventStore>().AddSingleton<PostgresInventory>()
            .AddSingleton<IInventoryEgaisReceipts>(provider => provider.GetRequiredService<PostgresInventory>())
            .AddSingleton<IInventoryEgaisWriteOffs>(provider => provider.GetRequiredService<PostgresInventory>())
            .AddSingleton<IInventoryMarkingWriteOffs>(provider => provider.GetRequiredService<PostgresInventory>())
            .AddSingleton<IInventoryMarkingReceipts>(provider => provider.GetRequiredService<PostgresInventory>())
            .AddSingleton<IInventoryMarkingCatalog>(provider => provider.GetRequiredService<PostgresInventory>());

    public static async Task MapInventoryAsync(this IEndpointRouteBuilder endpoints)
    {
        await endpoints.ServiceProvider.GetRequiredService<PostgresInventory>().InitializeAsync();
        endpoints.MapGrpcService<StockService>();
        endpoints.MapGrpcService<ReceptionService>();
        endpoints.MapGrpcService<CommercialService>();
        endpoints.MapGrpcService<LoyaltyService>();
    }
}

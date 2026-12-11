using System;
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace NimBus.WebApp.Services.AzureCost;

/// <summary>DI registration for optional Azure Cost Management visibility.</summary>
public static class AzureCostServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="AzureCostOptions"/>, the typed <see cref="IAzureCostClient"/> with
    /// Entra ARM bearer authentication, and the singleton <see cref="IAzureCostSnapshotService"/>.
    /// </summary>
    public static IServiceCollection AddNimBusAzureCostVisibility(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.Configure<AzureCostOptions>(configuration.GetSection(AzureCostOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<TokenCredential>(_ => new DefaultAzureCredential());

        services.AddHttpClient<IAzureCostClient, AzureCostClient>(http =>
        {
            http.BaseAddress = new Uri(AzureCostOptions.ArmBaseUrl);
        })
        .AddHttpMessageHandler(sp => new ArmAuthenticationHandler(sp.GetRequiredService<TokenCredential>()));

        services.AddSingleton<IAzureCostSnapshotService, AzureCostSnapshotService>();
        return services;
    }
}

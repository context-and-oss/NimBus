using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CrmErpDemo.Contracts.Demo.Traffic;

/// <summary>Wires simulated traffic into a demo API.</summary>
public static class TrafficRegistration
{
    /// <summary>
    /// Adds the traffic state, the generator and <typeparamref name="TActions"/>. The actions get
    /// a plain <see cref="HttpClient"/> of their own, not one from the client factory: the
    /// factory's defaults add the standard resilience handler, which would retry a failed
    /// simulated create into a duplicate. OpenTelemetry still traces the calls.
    /// </summary>
    public static IServiceCollection AddDemoTraffic<TActions>(this IServiceCollection services)
        where TActions : LoopbackTrafficActions
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(sp => new TrafficState(sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => LoopbackAddress.FromServer(sp.GetRequiredService<IServer>()));
        services.AddSingleton<ITrafficActions>(sp => ActivatorUtilities.CreateInstance<TActions>(
            sp, new HttpClient { Timeout = TimeSpan.FromSeconds(30) }));
        services.AddSingleton<IHostedService>(sp => new TrafficGenerator(
            sp.GetRequiredService<TrafficState>(),
            sp.GetRequiredService<ITrafficActions>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<TrafficGenerator>>()));
        return services;
    }

    /// <summary>
    /// Maps <c>GET</c> and <c>PUT /traffic</c> on <paramref name="admin"/> (the API's
    /// <c>/api/admin</c> group): the status for the admin panel, and start, stop and settings.
    /// </summary>
    public static IEndpointRouteBuilder MapTrafficEndpoints(this IEndpointRouteBuilder admin)
    {
        admin.MapGet("/traffic", (TrafficState state) => Results.Ok(state.Snapshot()));
        admin.MapPut("/traffic", (TrafficUpdate update, TrafficState state) => Results.Ok(state.Apply(update)));
        return admin;
    }
}

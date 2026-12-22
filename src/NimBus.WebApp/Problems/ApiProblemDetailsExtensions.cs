using Microsoft.AspNetCore.Mvc;

namespace NimBus.WebApp.Problems;

/// <summary>Registers the RFC 7807 problem responses for the <c>/api</c> surface.</summary>
public static class ApiProblemDetailsExtensions
{
    /// <summary>
    /// Adds the MVC filter that turns <c>/api</c> error results into problems. Pair it with
    /// <see cref="UseNimBusApiProblemDetails"/>, which covers bodyless errors and exceptions.
    /// </summary>
    public static IServiceCollection AddNimBusApiProblemDetails(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.Configure<MvcOptions>(options => options.Filters.Add<ApiProblemDetailsResultFilter>());
        return services;
    }

    /// <summary>
    /// Writes a problem for every <c>/api</c> error that ends without a body, and for unhandled
    /// exceptions. Register it before routing and authentication so their responses are covered.
    /// </summary>
    public static IApplicationBuilder UseNimBusApiProblemDetails(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<ApiProblemDetailsMiddleware>();
    }

    /// <summary>
    /// Answers every unmatched <c>/api</c> route with a 404 problem, ahead of the SPA fallback that
    /// would otherwise return <c>index.html</c> with 200. A path outside <c>/api/v1</c> may be one of
    /// the unversioned routes served before 6.0.0, so its problem says where the API is.
    /// </summary>
    public static IEndpointConventionBuilder MapNimBusApiNotFound(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.MapFallback("/api/{**path}", context =>
        {
            var detail = context.Request.Path.StartsWithSegments("/api/v1", StringComparison.OrdinalIgnoreCase)
                ? null
                : "The REST API is served under /api/v1. The unversioned /api routes were removed in NimBus 6.0.0.";
            return ApiProblems.WriteAsync(context, ApiProblems.Create(context, StatusCodes.Status404NotFound, detail));
        });
    }
}

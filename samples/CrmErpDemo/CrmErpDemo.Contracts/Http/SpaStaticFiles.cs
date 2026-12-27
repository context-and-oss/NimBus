using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;

namespace CrmErpDemo.Contracts.Http;

/// <summary>
/// Configures static file caching for the sample SPAs so <c>index.html</c> (served directly or
/// via SPA fallback) always sends <c>Cache-Control: no-cache</c>, while leaving hashed
/// <c>/assets/*</c> responses unchanged.
/// </summary>
public static class SpaStaticFiles
{
    /// <summary>
    /// Creates <see cref="StaticFileOptions"/> that sends <c>Cache-Control: no-cache</c> for
    /// direct <c>/index.html</c> requests and leaves all other static files untouched.
    /// </summary>
    public static StaticFileOptions CreateStaticFileOptions() => new()
    {
        OnPrepareResponse = static ctx =>
        {
            if (ctx.Context.Request.Path.Equals("/index.html", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Context.Response.GetTypedHeaders().CacheControl =
                    new CacheControlHeaderValue { NoCache = true };
            }
        },
    };

    /// <summary>
    /// Creates <see cref="StaticFileOptions"/> for the SPA fallback <c>index.html</c> response,
    /// always sending <c>Cache-Control: no-cache</c>.
    /// </summary>
    public static StaticFileOptions CreateFallbackOptions() => new()
    {
        OnPrepareResponse = static ctx =>
            ctx.Context.Response.GetTypedHeaders().CacheControl =
                new CacheControlHeaderValue { NoCache = true },
    };

    /// <summary>
    /// Registers static file serving with <c>no-cache</c> on <c>/index.html</c>.
    /// </summary>
    public static IApplicationBuilder UseSpaStaticFiles(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseStaticFiles(CreateStaticFileOptions());
    }

    /// <summary>
    /// Maps the SPA <c>index.html</c> fallback with <c>Cache-Control: no-cache</c> and ensures
    /// missing paths under <c>/assets/</c> return 404 instead of <c>index.html</c>.
    /// </summary>
    public static IEndpointConventionBuilder MapSpaFallback(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapFallback("/assets/{*path:nonfile}", () => Results.NotFound()).AllowAnonymous();
        return endpoints.MapFallbackToFile("index.html", CreateFallbackOptions());
    }
}

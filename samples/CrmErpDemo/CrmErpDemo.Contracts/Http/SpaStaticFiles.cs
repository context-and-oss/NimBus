using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;

namespace CrmErpDemo.Contracts.Http;

/// <summary>
/// Configures static file caching for the sample SPAs so <c>index.html</c> and unhashed root
/// files revalidate on every load while Vite's content-hashed <c>/assets/*</c> bundles remain
/// cacheable.
/// </summary>
public static class SpaStaticFiles
{
    /// <summary>
    /// Creates <see cref="StaticFileOptions"/> matching <c>NimBus.WebApp</c>: immutable one-year
    /// caching for <c>/assets/*</c> and <c>no-cache</c> for everything else (including direct
    /// requests to <c>/index.html</c>).
    /// </summary>
    public static StaticFileOptions CreateStaticFileOptions() => new()
    {
        OnPrepareResponse = static ctx =>
        {
            var path = ctx.Context.Request.Path.Value ?? string.Empty;
            var headers = ctx.Context.Response.GetTypedHeaders();
            if (path.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase))
            {
                headers.CacheControl = new CacheControlHeaderValue
                {
                    Public = true,
                    MaxAge = TimeSpan.FromDays(365),
                    Extensions = { new NameValueHeaderValue("immutable") },
                };
            }
            else
            {
                headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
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
    /// Registers static file serving with SPA cache headers.
    /// </summary>
    public static IApplicationBuilder UseSpaStaticFiles(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseStaticFiles(CreateStaticFileOptions());
    }

    /// <summary>
    /// Maps the SPA <c>index.html</c> fallback with <c>Cache-Control: no-cache</c>.
    /// </summary>
    public static IEndpointConventionBuilder MapSpaFallback(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.MapFallbackToFile("index.html", CreateFallbackOptions());
    }
}

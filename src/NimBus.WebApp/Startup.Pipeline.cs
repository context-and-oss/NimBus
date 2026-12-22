using NimBus.WebApp.Hubs;
using Microsoft.Net.Http.Headers;
using NimBus.WebApp.Middleware;
using NimBus.WebApp.Csrf;
using NimBus.WebApp.Mcp;
using NimBus.WebApp.Problems;
using NimBus.WebApp.RateLimiting;
using NimBus.WebApp.Versioning;
using NimBus.WebApp.Cors;
using NimBus.WebApp.Services.IntegrationIntelligence;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

namespace NimBus.WebApp;

public partial class Startup
{
    // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
    public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
    {
        var startupLogger = app.ApplicationServices.GetService<ILogger<Startup>>();
        if (startupLogger is not null)
        {
            if (app.ApplicationServices.GetService<LocalDevAuthBypassMarker>() is not null)
            {
                LogLocalDevAuthBypassEnabled(startupLogger);
            }

            if (app.ApplicationServices.GetService<IntelligenceSettingsSnapshot>()?.LoadFailed == true)
            {
                LogIntelligenceSettingsBootstrapFailed(startupLogger);
            }
        }
        if (env.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }
        else
        {
            UseNonApiExceptionHandler(app);
            // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
            app.UseHsts();
        }

        // Every /api error ends as an RFC 7807 problem: bodyless statuses (ForbidResult, the auth
        // handlers' 401/403, unmatched routes) and unhandled exceptions. Ahead of routing and
        // authentication so their responses are covered; inside the developer exception page.
        app.UseNimBusApiProblemDetails();

        // Health probes (/health, /alive, /ready) are polled over HTTP by Aspire and container
        // orchestrators; keep them from 307-redirecting to HTTPS while every other route redirects.
        app.UseWhen(
            ctx => !IsHealthProbePath(ctx.Request.Path),
            branch => branch.UseHttpsRedirection());

        // Response compression MUST run before UseStaticFiles and UseRouting.
        // The static-file middleware short-circuits the request and writes
        // the response body inline; if compression sits *after* it, the SPA bundle
        // ships uncompressed because the encoding is selected too late to apply to the
        // already-written stream. Routing/endpoint middleware has the same hazard for
        // JSON API responses. Do not move this call below either of them.
        app.UseResponseCompression();

        // Add security headers to all responses
        app.UseMiddleware<SecurityHeadersMiddleware>();

        app.UseRouting();

        // After routing, so the endpoint is known: deprecated /api/… routes announce /api/v1/….
        app.UseNimBusLegacyApiRouteHeaders();

        // Cross-origin calls to /api from Cors:AllowedOrigins, before authentication so a
        // preflight is answered rather than challenged. A no-op when no origin is configured.
        app.UseNimBusApiCors();

        // Serve the Brotli/gzip siblings the Vite build emits next to each
        // asset, before the SPA static-file middleware. When the client
        // accepts the encoding and the sibling exists on disk the request
        // is rewritten to it and Content-Encoding/Vary are set; otherwise
        // the request falls through and the plain asset is served (with
        // dynamic response compression above as the fallback).
        var spaAssetRoot = System.IO.Path.Combine(env.ContentRootPath, "ClientApp", "build", "public");
        if (System.IO.Directory.Exists(spaAssetRoot))
        {
            app.UseMiddleware<PrecompressedStaticFileMiddleware>(
                (Microsoft.Extensions.FileProviders.IFileProvider)new Microsoft.Extensions.FileProviders.PhysicalFileProvider(spaAssetRoot));

            // Serve the built SPA bundle. Must stay inside the Directory.Exists guard:
            // PhysicalFileProvider throws on a missing root, and unit-test hosts run
            // without a built SPA (see the matching guard on the fallback below).
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(spaAssetRoot),

                // Resolve the rewritten `.js.br` / `.css.gz` paths back to the
                // underlying asset's Content-Type so precompressed responses
                // keep their real type instead of application/octet-stream.
                ContentTypeProvider = new PrecompressedContentTypeProvider(),
                OnPrepareResponse = ctx =>
                {
                    var path = ctx.Context.Request.Path.Value ?? string.Empty;
                    var headers = ctx.Context.Response.GetTypedHeaders();
                    if (path.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase))
                    {
                        // Vite emits content-hashed filenames under /assets/ — the bytes
                        // for a given URL never change, so cache them aggressively and skip
                        // revalidation entirely. A new deploy ships new hashes, new URLs.
                        headers.CacheControl = new CacheControlHeaderValue
                        {
                            Public = true,
                            MaxAge = TimeSpan.FromDays(365),
                            Extensions = { new NameValueHeaderValue("immutable") },
                        };
                    }
                    else
                    {
                        // Unhashed root assets (favicon, etc.) must revalidate so a deploy
                        // is picked up without serving stale bytes.
                        headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
                    }
                },
            });
        }

        // OpenAPI / Swagger UI publishes the management API surface, so keep
        // it gated to Development. Production hosts should not expose the
        // schema (or the "try it out" UI) anonymously.
        if (env.IsDevelopment())
        {
            app.UseOpenApi();
            app.UseSwaggerUi();
        }

        // Origin and loopback checks for /mcp, ahead of authentication. No-op when MCP is off.
        app.UseNimBusOperatorMcpGuard();

        app.UseAuthentication();
        app.UseAuthorization();

        // After authorization: the token it hands the SPA is bound to the signed-in user (#296).
        app.UseNimBusAntiforgeryTokenCookie();

        // After UseAuthorization, not right after UseRouting: the admin and
        // search partitions key on HttpContext.User, which UseAuthentication
        // populates. Placed earlier, every authenticated caller collapses
        // into one anonymous partition and two operators throttle each other.
        // Still satisfies the ordering contract — after UseRouting(), before
        // UseEndpoints(...) — which is what endpoint policy resolution needs.
        // Side benefit: unauthorized requests are rejected before they can
        // consume a permit.
        // Agent keys and dashboard tokens authenticate inside MVC; name them for the limiter first.
        app.UseNimBusRateLimitCallers();
        app.UseRateLimiter();

        app.UseEndpoints(endpoints =>
        {
            endpoints.MapHealthChecks("/health");
            endpoints.MapHealthChecks("/alive", new HealthCheckOptions
            {
                Predicate = r => r.Tags.Contains("live")
            });
            endpoints.MapHealthChecks("/ready", new HealthCheckOptions
            {
                Predicate = r => r.Tags.Contains("ready")
            });
            endpoints.MapHub<GridEventsHub>(Constants.AppEndpoints.GridEventHub, options =>
            {
                // Close long-lived connections when the backing authentication ticket expires
                // (e.g. Identity or Entra cookie expiry) so claim-based grants cannot outlive
                // the session indefinitely.
                options.CloseOnAuthenticationExpiration = true;
            });
            endpoints.MapNimBusOperatorMcp();
            endpoints.MapControllers();
            var loginPath = app.ApplicationServices.GetService(
                Type.GetType("NimBus.Extensions.Identity.INimBusIdentityMarker, NimBus.Extensions.Identity")
                ?? typeof(object)) != null ? "/account/login" : "/login";
            var fallbackOptions = new StaticFileOptions
            {
                OnPrepareResponse = ctx => PrepareSpaResponse(ctx.Context, loginPath),
            };

            // The SPA (index.html included) lives only under ClientApp/build/public —
            // wwwroot holds no copy, so the fallback must use the SPA file provider
            // rather than the default WebRoot one. The Directory.Exists guard keeps
            // hosts without a built SPA (unit tests) constructible.
            // The Monitor wall's shell loads without a session: a wall display authenticates its API
            // calls with a dashboard token carried in the URL fragment, which the server never
            // sees, so it cannot tell here whether one is coming. The shell is static and holds no
            // data. A separate endpoint, because MapFallbackToFile rewrites the request path to the
            // file before OnPrepareResponse runs. Routing is case-insensitive; /Monitor/x is not
            // matched and keeps redirecting.
            var monitorShellOptions = new StaticFileOptions
            {
                OnPrepareResponse = ctx => ctx.Context.Response.GetTypedHeaders().CacheControl =
                    new CacheControlHeaderValue { NoCache = true, NoStore = true, MustRevalidate = true },
            };

            if (System.IO.Directory.Exists(spaAssetRoot))
            {
                var spaFiles = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(spaAssetRoot);
                fallbackOptions.FileProvider = spaFiles;
                monitorShellOptions.FileProvider = spaFiles;
            }

            // An unknown /api route is a 404 problem, never the SPA's index.html.
            endpoints.MapNimBusApiNotFound();
            endpoints.MapFallbackToFile("Monitor", "index.html", monitorShellOptions);
            endpoints.MapFallbackToFile("index.html", fallbackOptions);
        });
    }

    internal static void PrepareSpaResponse(HttpContext context, string loginPath)
    {
        // A cached index.html may reference asset hashes removed by a deploy.
        context.Response.GetTypedHeaders().CacheControl =
            new CacheControlHeaderValue { NoCache = true, NoStore = true, MustRevalidate = true };

        if (context.User.Identity?.IsAuthenticated != true)
        {
            context.Response.Redirect(loginPath);
            return;
        }

        // Start sidebar reads while the browser downloads the app. Match the
        // credentials mode in prefetch.js so fetch consumes the preloads.
        // The token-capable Monitor shell has its own fallback without these hints.
        context.Response.Headers.Link =
            "</api/v1/endpoint/status/count>; rel=preload; as=fetch; crossorigin=use-credentials, " +
            "</api/v1/access-control/me>; rel=preload; as=fetch; crossorigin=use-credentials";
    }

    /// <summary>
    /// Outside Development, ends an unhandled exception on a non-<c>/api</c> path as a generic 500.
    /// <c>/api</c> exceptions never reach it: <c>UseNimBusApiProblemDetails</c>, registered after it, answers them as problems.
    /// </summary>
    internal static void UseNonApiExceptionHandler(IApplicationBuilder app)
    {
        // An inline handler rather than a re-executed route: the WebApp has no error page to
        // re-execute. The middleware logs the exception; the body discloses nothing about it.
        app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            ExceptionHandler = context =>
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                context.Response.ContentType = "text/plain";
                return context.Response.WriteAsync("An unexpected error occurred.");
            },
        });
    }

    internal static bool IsHealthProbePath(PathString path) =>
        path.Equals("/health", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/alive", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/ready", StringComparison.OrdinalIgnoreCase);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Local development authentication bypass is ENABLED. This should NEVER be used in production!")]
    private static partial void LogLocalDevAuthBypassEnabled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failure intelligence settings could not be loaded during startup; classification is disabled until a successful restart.")]
    private static partial void LogIntelligenceSettingsBootstrapFailed(ILogger logger);
}

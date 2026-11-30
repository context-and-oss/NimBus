using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NimBus.Extensions.Identity.Data;
using NimBus.Extensions.Identity.Services;

namespace NimBus.Extensions.Identity;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers NimBus Identity with the DI container using a SQL Server connection string.
    /// </summary>
    public static IServiceCollection AddNimBusIdentity(this IServiceCollection services, string connectionString)
    {
        return services.AddNimBusIdentity(options => options.ConnectionString = connectionString);
    }

    /// <summary>
    /// Registers NimBus Identity with the DI container.
    /// </summary>
    public static IServiceCollection AddNimBusIdentity(this IServiceCollection services, Action<NimBusIdentityOptions> configure)
    {
        var options = new NimBusIdentityOptions();
        configure(options);

        if (string.IsNullOrEmpty(options.ConnectionString))
            throw new ArgumentException("ConnectionString must be specified.", nameof(configure));

        if (IdentityEmailLinks.IsConfigured(options.PublicBaseUrl)
            && IdentityEmailLinks.Validate(options.PublicBaseUrl!) is { } publicBaseUrlError)
            throw new ArgumentException(publicBaseUrlError, nameof(configure));

        services.AddSingleton(options);
        services.TryAddSingleton<INimBusIdentityMarker, NimBusIdentityMarker>();

        services.AddDbContext<NimBusIdentityDbContext>(db =>
            db.UseSqlServer(options.ConnectionString)
              .ReplaceService<IModelCacheKeyFactory, NimBusIdentityModelCacheKeyFactory>());

        services.AddIdentity<NimBusUser, IdentityRole>(identity =>
            {
                identity.SignIn.RequireConfirmedEmail = options.RequireEmailConfirmation;
                identity.Password.RequireDigit = true;
                identity.Password.RequireLowercase = true;
                identity.Password.RequireUppercase = true;
                identity.Password.RequireNonAlphanumeric = false;
                identity.Password.RequiredLength = 12;
                identity.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
                identity.Lockout.MaxFailedAccessAttempts = 5;
                identity.User.RequireUniqueEmail = true;
            })
            .AddEntityFrameworkStores<NimBusIdentityDbContext>()
            .AddDefaultTokenProviders();

        services.ConfigureApplicationCookie(cookie =>
        {
            cookie.LoginPath = "/account/login";
            cookie.LogoutPath = "/account/logout";
            cookie.AccessDeniedPath = "/account/login";
            cookie.Cookie.Name = "NimBus.Identity";
            cookie.Cookie.HttpOnly = true;
            cookie.Cookie.SecurePolicy = Microsoft.AspNetCore.Http.CookieSecurePolicy.Always;
            // SameSite=Lax underwrites the no-anti-forgery decision on
            // /api/auth/logout — cross-site POSTs from a hostile origin don't
            // carry the cookie, so the worst case is "unexpected logout from a
            // top-level navigation", not silent data destruction. Set
            // explicitly rather than relying on the ASP.NET Core default.
            cookie.Cookie.SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax;
            cookie.ExpireTimeSpan = TimeSpan.FromHours(8);
            cookie.SlidingExpiration = true;

            // Anonymous requests to the SignalR hub or the JSON API surface
            // get a clean 401 (or 403 on access-denied) instead of the
            // default 302 redirect to /account/login — the SignalR client
            // cannot follow the 302 and the SPA's fetch caller misinterprets
            // it as an opaque CORS / redirect failure. See spec 010
            // FR-011 / FR-012 and <see cref="NimBusCookieAuthenticationEvents"/>.
            cookie.Events = NimBusCookieAuthenticationEvents.Create();
        });

        services.AddTransient<IEmailSender, SmtpEmailSender>();
        services.AddTransient<IClaimsTransformation, NimBusClaimsTransformation>();

        services.AddHostedService<IdentityInitializerHostedService>();

        return services;
    }
}

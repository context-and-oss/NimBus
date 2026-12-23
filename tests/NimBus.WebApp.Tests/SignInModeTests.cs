#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.ManagementApi;

namespace NimBus.WebApp.Tests;

/// <summary>
/// The sidebar's account footer in every sign-in mode, against the real Startup: who
/// <c>/api/v1/me</c> says is signed in and how, what the matching sign-out does, and where it
/// lands. Sessions are cookies protected by the host's own cookie options, so nothing reaches Entra.
/// </summary>
[TestClass]
public class SignInModeTests
{
    private const string Tenant = "00000000-0000-0000-0000-000000000002";
    private const string ClientId = "00000000-0000-0000-0000-000000000001";
    private const string Authority = "https://login.microsoftonline.com/" + Tenant;
    private const string EntraSignOut = "/MicrosoftIdentity/Account/SignOut";
    private const string SignedOut = "/signed-out";
    private static readonly Uri BaseAddress = new("https://localhost/");
    private static readonly SymmetricSecurityKey SigningKey = new(Encoding.UTF8.GetBytes("a-test-signing-key-of-at-least-32-bytes"));

    [TestMethod]
    [DataRow("entra", "entra", "Demo Operator", "entra")]
    [DataRow("identity", "identity", "demo.operator@example.com", "identity")]
    [DataRow("dual", "identity", "demo.operator@example.com", "identity")]
    [DataRow("dual", "identity+entra", "demo.operator@example.com", "identity")]
    [DataRow("local", "none", "Local Developer", "localDevelopment")]
    public async Task Me_answers_the_callers_name_and_sign_in_mode_and_nothing_else(
        string mode, string session, string name, string signInMode)
    {
        using var host = await StartAsync(mode);
        using var client = CreateClient(host, session);

        using var response = await client.GetAsync("/api/v1/me");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(name, body.RootElement.GetProperty("name").GetString());
        Assert.IsTrue(body.RootElement.TryGetProperty("signInMode", out var actual), "The answer carries no sign-in mode.");
        Assert.AreEqual(signInMode, actual.GetString());
        // The generated type always writes its (empty) extension-data bag.
        CollectionAssert.AreEquivalent(
            new[] { "name", "signInMode", "additionalProperties" },
            body.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.AreEqual(0, body.RootElement.GetProperty("additionalProperties").EnumerateObject().Count());
    }

    // The mode follows the ticket of the scheme that authenticated the request, not what is configured.
    [TestMethod]
    [DataRow("entra", "OpenIdConnect", UserInfoSignInMode.Entra)]
    [DataRow("identity", "Identity.Application", UserInfoSignInMode.Identity)]
    [DataRow("identity+entra", "OpenIdConnect", UserInfoSignInMode.Entra)]
    [DataRow("identity+entra", "Identity.Application", UserInfoSignInMode.Identity)]
    [DataRow("bearer", "Bearer", UserInfoSignInMode.Entra)]
    [DataRow("none", "OpenIdConnect", null)]
    public async Task With_both_modes_configured_the_mode_is_the_one_that_authenticated_the_request(
        string session, string scheme, UserInfoSignInMode? expected)
    {
        using var host = await StartAsync("dual");
        using var scope = host.Services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("localhost");
        context.Request.Headers.Cookie = SessionCookies(host, session);
        if (session == "bearer")
            context.Request.Headers.Authorization = "Bearer " + BearerToken();
        var result = await context.AuthenticateAsync(scheme);
        Assert.AreEqual(expected is not null, result.Succeeded);
        context.Features.Set<IAuthenticateResultFeature>(new AuthenticateResultFeature { AuthenticateResult = result });

        Assert.AreEqual(expected, ApplicationImplementation.GetSignInMode(context));
    }

    [TestMethod]
    [DataRow("entra")]
    [DataRow("identity")]
    [DataRow("dual")]
    public async Task Me_refuses_a_caller_without_a_session(string mode)
    {
        using var host = await StartAsync(mode);
        using var client = CreateClient(host, "none");

        using var response = await client.GetAsync("/api/v1/me");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    [DataRow("identity")]
    [DataRow("dual")]
    public async Task The_Identity_sign_out_ends_the_browsers_session_and_the_next_page_is_the_login_form(string mode)
    {
        using var host = await StartAsync(mode);
        using var browser = CreateClient(host, "identity");
        await AssertMeAnswersAsync(browser, HttpStatusCode.OK);

        using var signOut = await browser.PostAsync("/api/v1/auth/logout", content: null);

        Assert.AreEqual(HttpStatusCode.NoContent, signOut.StatusCode);
        await AssertMeAnswersAsync(browser, HttpStatusCode.Unauthorized);
        using var landing = await browser.GetAsync("/account/login");
        Assert.AreEqual(HttpStatusCode.OK, landing.StatusCode);
    }

    [TestMethod]
    [DataRow("entra")]
    [DataRow("dual")]
    public async Task The_Entra_sign_out_ends_the_browsers_session_and_lands_on_the_signed_out_page(string mode)
    {
        using var host = await StartAsync(mode);
        var cookies = new CookieContainer();
        using var browser = CreateClient(host, "entra", cookies);
        // With both modes configured an Entra session is not accepted, so there the cookie itself
        // is the only thing that shows the sign-out worked.
        await AssertMeAnswersAsync(browser, mode == "entra" ? HttpStatusCode.OK : HttpStatusCode.Unauthorized);
        CollectionAssert.Contains(CookieNames(cookies), ".AspNetCore.Cookies");

        using var signOut = await browser.GetAsync(EntraSignOut);

        Assert.AreEqual(HttpStatusCode.Redirect, signOut.StatusCode);
        CollectionAssert.DoesNotContain(CookieNames(cookies), ".AspNetCore.Cookies");
        await AssertMeAnswersAsync(browser, HttpStatusCode.Unauthorized);
        var endSession = signOut.Headers.Location!;
        Assert.AreEqual(Authority + "/oauth2/v2.0/logout", endSession.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(endSession.Query);
        Assert.AreEqual("https://localhost/signout-callback-oidc", query["post_logout_redirect_uri"].ToString());

        // Entra ends its own session, then sends the browser back with the state it was given.
        using var callback = await browser.GetAsync("/signout-callback-oidc?state=" + Uri.EscapeDataString(query["state"].ToString()));
        Assert.AreEqual(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.AreEqual("https://localhost" + SignedOut, callback.Headers.Location?.OriginalString);

        // The end of the journey: a page, not a challenge that would sign the person in again.
        using var landing = await browser.GetAsync(callback.Headers.Location);
        Assert.AreEqual(HttpStatusCode.OK, landing.StatusCode);
        await AssertMeAnswersAsync(browser, HttpStatusCode.Unauthorized);
    }

    // An explicit "/" is a choice too, although it starts a new sign-in.
    [TestMethod]
    [DataRow("/goodbye")]
    [DataRow("/")]
    public async Task A_configured_landing_page_wins_over_the_signed_out_page(string configured)
    {
        using var host = await StartAsync("entra", signedOutRedirectUri: configured);
        using var client = CreateClient(host, "entra");

        using var signOut = await client.GetAsync(EntraSignOut);
        var state = QueryHelpers.ParseQuery(signOut.Headers.Location!.Query)["state"].ToString();
        using var callback = await client.GetAsync("/signout-callback-oidc?state=" + Uri.EscapeDataString(state));

        Assert.AreEqual("https://localhost" + configured, callback.Headers.Location?.OriginalString);
    }

    [TestMethod]
    [DataRow("entra", "none")]
    [DataRow("entra", "entra")]
    [DataRow("identity", "identity")]
    [DataRow("dual", "identity")]
    [DataRow("local", "none")]
    public async Task The_signed_out_page_is_the_same_static_page_for_everyone(string mode, string session)
    {
        using var host = await StartAsync(mode);
        using var client = CreateClient(host, session);

        using var response = await client.GetAsync(SignedOut);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.IsFalse(response.Headers.Contains("Set-Cookie"));
        Assert.AreEqual("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.AreEqual("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        var policy = response.Headers.GetValues("Content-Security-Policy").Single();
        StringAssert.Contains(policy, "default-src 'self'", StringComparison.Ordinal);
        StringAssert.Contains(policy, "frame-ancestors 'none'", StringComparison.Ordinal);
        var page = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(page, "You have signed out", StringComparison.Ordinal);
        AssertLinksOnlyToTheStartPage(page);

        // Nothing about the person, the sign-in mode, the version or the configuration.
        var version = ApplicationImplementation.GetPackageVersion(typeof(NimBus.Core.IPlatform).Assembly);
        foreach (var secret in new[] { "Demo Operator", "demo.operator", "Local Developer", "Entra", "Microsoft", "Identity", Tenant, ClientId, "DemoEnvironment", version })
            Assert.IsFalse(page.Contains(secret, StringComparison.OrdinalIgnoreCase), $"The page names '{secret}'.");
    }

    [TestMethod]
    [DataRow("?returnUrl=https://evil.example.com/")]
    [DataRow("?post_logout_redirect_uri=https://evil.example.com/&state=evil")]
    [DataRow("?ReturnUrl=%2F%2Fevil.example.com&redirect_uri=%22%3E%3Cscript%3Eevil()%3C/script%3E")]
    public async Task The_signed_out_page_ignores_what_the_request_asks_for(string query)
    {
        using var host = await StartAsync("entra");
        using var client = CreateClient(host, "none");
        var plain = await client.GetStringAsync(SignedOut);

        using var request = new HttpRequestMessage(HttpMethod.Get, SignedOut + query);
        request.Headers.Referrer = new Uri("https://evil.example.com/");
        request.Headers.Add("X-Forwarded-Host", "evil.example.com");
        using var response = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsNull(response.Headers.Location);
        Assert.IsFalse(response.Headers.Contains("Refresh"));
        Assert.AreEqual(plain, await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    [DataRow("?state=evil&post_logout_redirect_uri=https://evil.example.com/&returnUrl=https://evil.example.com/")]
    [DataRow("?returnUrl=https://evil.example.com/")]
    public async Task The_sign_out_callback_never_redirects_to_an_address_from_the_request(string query)
    {
        using var host = await StartAsync("entra");
        using var client = CreateClient(host, "none");

        using var response = await client.GetAsync("/signout-callback-oidc" + query);

        // Only a state this host protected carries a target; anything else redirects nowhere.
        Assert.IsNull(response.Headers.Location);
    }

    private static void AssertLinksOnlyToTheStartPage(string page)
    {
        var links = System.Text.RegularExpressions.Regex
            .Matches(page, "(?:href|src|action|content)\\s*=\\s*\"([^\"]*)\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1))
            .Select(m => m.Groups[1].Value)
            .Where(v => v.Contains('/', StringComparison.Ordinal) || v.Contains(':', StringComparison.Ordinal))
            .ToArray();
        CollectionAssert.AreEqual(new[] { "/" }, links);
        Assert.IsFalse(page.Contains("<script", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(page.Contains("http-equiv", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task AssertMeAnswersAsync(HttpClient client, HttpStatusCode expected)
    {
        using var response = await client.GetAsync("/api/v1/me");
        Assert.AreEqual(expected, response.StatusCode);
    }

    private static string[] CookieNames(CookieContainer cookies) =>
        cookies.GetCookies(BaseAddress).Select(c => c.Name).ToArray();

    // A client that keeps its cookies like a browser, so a sign-out acts on the session it holds.
    private static HttpClient CreateClient(IHost host, string session, CookieContainer? cookies = null)
    {
        cookies ??= new CookieContainer();
        cookies.MaxCookieSize = 16 * 1024;
        foreach (var cookie in SessionCookies(host, session).Split("; ", StringSplitOptions.RemoveEmptyEntries))
            cookies.SetCookies(BaseAddress, cookie + "; path=/; secure; httponly");

        return new HttpClient(new CookieHandler(cookies, host.GetTestServer().CreateHandler())) { BaseAddress = BaseAddress };
    }

    private sealed class CookieHandler(CookieContainer cookies, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (cookies.GetCookieHeader(uri) is { Length: > 0 } header)
                request.Headers.Add("Cookie", header);

            var response = await base.SendAsync(request, cancellationToken);
            if (response.Headers.TryGetValues("Set-Cookie", out var received))
            {
                foreach (var cookie in received)
                    cookies.SetCookies(uri, cookie);
            }

            return response;
        }
    }

    // As Entra issues an access token for the API, signed with the key the host is told to trust.
    private static string BearerToken() => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = Authority + "/v2.0",
        Audience = ClientId,
        Expires = DateTime.UtcNow.AddMinutes(5),
        Claims = new Dictionary<string, object> { ["name"] = "Demo Operator", ["scp"] = "access_as_user", ["tid"] = Tenant },
        SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
    });

    private static string SessionCookies(IHost host, string session)
    {
        var cookies = new List<string>();
        if (session.Contains("identity", StringComparison.Ordinal)) cookies.Add(IdentityCookie(host));
        if (session.Contains("entra", StringComparison.Ordinal)) cookies.Add(EntraCookie(host));
        return string.Join("; ", cookies);
    }

    private sealed class AuthenticateResultFeature : IAuthenticateResultFeature
    {
        public AuthenticateResult? AuthenticateResult { get; set; }
    }

    // As the OpenID Connect handler issues it: the validated token's identity in the "Cookies"
    // scheme's ticket, marked with the remote scheme that signed the person in.
    private static string EntraCookie(IHost host)
    {
        var identity = new ClaimsIdentity(
            [
                new Claim("name", "Demo Operator"),
                new Claim("preferred_username", "demo.operator@example.com"),
                new Claim("oid", "00000000-0000-0000-0000-0000000000aa"),
                new Claim("tid", Tenant),
            ],
            "AuthenticationTypes.Federation", "preferred_username", ClaimTypes.Role);
        var properties = new AuthenticationProperties();
        properties.Items[".AuthScheme"] = OpenIdConnectDefaults.AuthenticationScheme;
        return Cookie(host, CookieAuthenticationDefaults.AuthenticationScheme, identity, properties);
    }

    private static string IdentityCookie(IHost host)
    {
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "demo-id"), new Claim(ClaimTypes.Name, "demo.operator@example.com")],
            IdentityConstants.ApplicationScheme);
        return Cookie(host, IdentityConstants.ApplicationScheme, identity, new AuthenticationProperties());
    }

    private static string Cookie(IHost host, string scheme, ClaimsIdentity identity, AuthenticationProperties properties)
    {
        var options = host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(scheme);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), properties, scheme);
        return $"{options.Cookie.Name}={options.TicketDataFormat.Protect(ticket)}";
    }

    private static async Task<IHost> StartAsync(string mode, string? signedOutRedirectUri = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["NimBus:StorageProvider"] = "sqlserver",
            ["SqlConnection"] = "Server=localhost;Database=unused;Integrated Security=true;TrustServerCertificate=true",
            ["ServiceBusNamespace"] = "unit-test",
            ["Environment"] = "DemoEnvironment",
        };
        var entra = mode is "entra" or "dual";
        if (entra)
        {
            settings["AzureAd:Instance"] = "https://login.microsoftonline.com/";
            settings["AzureAd:TenantId"] = Tenant;
            settings["AzureAd:ClientId"] = ClientId;
            if (signedOutRedirectUri is not null)
                settings["AzureAd:SignedOutRedirectUri"] = signedOutRedirectUri;
        }

        if (mode is "identity" or "dual")
            settings["NimBusIdentity:ConnectionString"] = "Server=localhost;Database=unused;Integrated Security=true";
        if (mode == "local")
            settings["EnableLocalDevAuthentication"] = "true";

        return await new HostBuilder()
            .UseEnvironment(mode == "local" ? "Development" : "Production")
            .ConfigureAppConfiguration(builder => builder.AddInMemoryCollection(settings))
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.None))
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices((context, services) =>
                {
                    new Startup(context.Configuration, context.HostingEnvironment).ConfigureServices(services);

                    // Background work would reach Service Bus and SQL Server.
                    foreach (var hosted in services.Where(s => s.ServiceType == typeof(IHostedService)).ToList())
                        services.Remove(hosted);

                    if (entra)
                        UseStaticEntraMetadata(services);
                });
                web.Configure((context, app) =>
                    new Startup(context.Configuration, context.HostingEnvironment).Configure(app, context.HostingEnvironment));
            })
            .StartAsync();
    }

    // The handler would otherwise download the tenant's OpenID Connect metadata.
    private static void UseStaticEntraMetadata(IServiceCollection services)
    {
        var metadata = new OpenIdConnectConfiguration
        {
            Issuer = Authority + "/v2.0",
            AuthorizationEndpoint = Authority + "/oauth2/v2.0/authorize",
            TokenEndpoint = Authority + "/oauth2/v2.0/token",
            EndSessionEndpoint = Authority + "/oauth2/v2.0/logout",
        };
        services.PostConfigure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, options =>
        {
            options.Configuration = metadata;
            options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata);
        });
        services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
        {
            options.Configuration = metadata;
            options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata);
            options.TokenValidationParameters.IssuerSigningKey = SigningKey;
            options.TokenValidationParameters.ValidAudience = ClientId;
            options.TokenValidationParameters.IssuerValidator = (issuer, _, _) => issuer == metadata.Issuer
                ? issuer
                : throw new SecurityTokenInvalidIssuerException();
        });
    }
}

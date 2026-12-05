#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Extensions.Identity.Controllers;
using NimBus.Extensions.Identity.Data;

namespace NimBus.Extensions.Identity.Tests;

/// <summary>
/// Security review M5 and its low-severity companions: email links come only from
/// <see cref="NimBusIdentityOptions.PublicBaseUrl"/>, and login and reset-password do not reveal
/// whether an account exists. Live SQL Server (NIMBUS_SQL_TEST_CONNECTION), like the other
/// Identity tests.
/// </summary>
[TestClass]
public class AccountControllerTests
{
    private const string BaseUrl = "https://nimbus.example.com";
    private const string Attacker = "attacker.example";
    private const string Password = "Correct!Pass123";

    // ---- AC1 / AC3: reset link -------------------------------------------------------------

    [TestMethod]
    public async Task ForgotPassword_link_uses_the_configured_base_url_not_the_request_host()
    {
        await using var harness = await Harness.CreateAsync(BaseUrl);
        await harness.SeedAsync("victim@example.com", confirmed: true);

        var result = await harness.Controller().ForgotPassword("victim@example.com");

        Assert.AreEqual("If an account with that email exists, a reset link has been sent.", ((ViewResult)result).ViewData["Message"]);
        var mail = harness.Mail.Sent.Single();
        var link = ExtractLink(mail.Body);
        StringAssert.StartsWith(link, BaseUrl + "/account/reset-password?token=", StringComparison.Ordinal);
        Assert.IsFalse(mail.Body.Contains(Attacker, StringComparison.OrdinalIgnoreCase), mail.Body);

        // The URL-encoded token decodes back to a token that resets the password.
        var token = PublicBaseUrlTests.ParseQuery(new Uri(link).Query)["token"];
        var reset = await harness.Controller().ResetPassword("victim@example.com", token, "Brand!NewPass123", "Brand!NewPass123");
        Assert.AreEqual("Password has been reset. You can now sign in.", ((ViewResult)reset).ViewData["Message"]);
    }

    // ---- AC2: confirm link -----------------------------------------------------------------

    [TestMethod]
    public async Task Register_confirm_link_uses_the_configured_base_url_not_the_request_host()
    {
        await using var harness = await Harness.CreateAsync(BaseUrl, allowRegistration: true);

        var result = await harness.Controller().Register("new@example.com", "New", Password, Password);

        Assert.AreEqual("ConfirmEmail", ((ViewResult)result).ViewName);
        var mail = harness.Mail.Sent.Single();
        var link = ExtractLink(mail.Body);
        StringAssert.StartsWith(link, BaseUrl + "/account/confirm-email?", StringComparison.Ordinal);
        var query = PublicBaseUrlTests.ParseQuery(new Uri(link).Query);
        Assert.IsTrue(query.ContainsKey("userId") && query.ContainsKey("token"), link);
        Assert.IsFalse(mail.Body.Contains(Attacker, StringComparison.OrdinalIgnoreCase), mail.Body);
    }

    // ---- AC4: unset base URL fails closed --------------------------------------------------

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public async Task Unset_base_url_sends_no_mail_logs_an_error_and_answers_as_usual(string? baseUrl)
    {
        await using var harness = await Harness.CreateAsync(baseUrl, allowRegistration: true);
        await harness.SeedAsync("victim@example.com", confirmed: true);

        var forgot = (ViewResult)await harness.Controller().ForgotPassword("victim@example.com");
        var register = (ViewResult)await harness.Controller().Register("new@example.com", "New", Password, Password);

        Assert.AreEqual(0, harness.Mail.Sent.Count);
        Assert.AreEqual("If an account with that email exists, a reset link has been sent.", forgot.ViewData["Message"]);
        Assert.IsNull(forgot.ViewName);
        Assert.AreEqual("ConfirmEmail", register.ViewName);
        Assert.AreEqual("Registration successful. Please check your email to confirm your account.", register.ViewData["Message"]);
        Assert.AreEqual(2, harness.Log.Errors.Count(m => m.Contains("NimBusIdentity:PublicBaseUrl", StringComparison.Ordinal)));
    }

    // ---- AC7 / AC8: login ------------------------------------------------------------------

    [TestMethod]
    public async Task Login_failures_look_the_same_for_unknown_confirmed_and_unconfirmed_accounts()
    {
        await using var harness = await Harness.CreateAsync(BaseUrl);
        await harness.SeedAsync("confirmed@example.com", confirmed: true);
        await harness.SeedAsync("unconfirmed@example.com", confirmed: false);

        var unknown = (ViewResult)await harness.Controller().Login("nobody@example.com", "Wrong!Pass1234");
        var confirmed = (ViewResult)await harness.Controller().Login("confirmed@example.com", "Wrong!Pass1234");
        var unconfirmed = (ViewResult)await harness.Controller().Login("unconfirmed@example.com", "Wrong!Pass1234");

        foreach (var result in new[] { unknown, confirmed, unconfirmed })
        {
            Assert.IsNull(result.ViewName);
            Assert.IsNull(result.StatusCode);
            Assert.AreEqual("Invalid email or password.", result.ViewData["Error"]);
        }
    }

    [TestMethod]
    public async Task Correct_password_on_an_unconfirmed_account_asks_for_confirmation_without_signing_in()
    {
        await using var harness = await Harness.CreateAsync(BaseUrl);
        await harness.SeedAsync("unconfirmed@example.com", confirmed: false);

        var result = await harness.Controller().Login("unconfirmed@example.com", Password);

        var view = (ViewResult)result;
        Assert.AreEqual("Please confirm your email before signing in.", view.ViewData["Error"]);
        Assert.AreEqual(0, harness.HttpContext.Response.Headers.SetCookie.Count, "the unconfirmed user must not be signed in");
    }

    [TestMethod]
    public async Task Login_for_an_unknown_email_verifies_a_password_hash_once()
    {
        await using var harness = await Harness.CreateAsync(BaseUrl);
        harness.Hasher.VerifyCalls = 0;

        await harness.Controller().Login("nobody@example.com", "Wrong!Pass1234");

        Assert.AreEqual(1, harness.Hasher.VerifyCalls);
    }

    // ---- AC9: reset-password ---------------------------------------------------------------

    [TestMethod]
    public async Task ResetPassword_answers_the_same_for_an_unknown_email_and_a_bad_token()
    {
        await using var harness = await Harness.CreateAsync(BaseUrl);
        await harness.SeedAsync("known@example.com", confirmed: true);

        var unknown = (ViewResult)await harness.Controller().ResetPassword("nobody@example.com", "bogus", "Brand!NewPass123", "Brand!NewPass123");
        var badToken = (ViewResult)await harness.Controller().ResetPassword("known@example.com", "bogus", "Brand!NewPass123", "Brand!NewPass123");

        Assert.AreEqual(badToken.ViewName, unknown.ViewName);
        Assert.AreEqual(badToken.StatusCode, unknown.StatusCode);
        Assert.IsNotNull(badToken.ViewData["Error"]);
        Assert.AreEqual(badToken.ViewData["Error"], unknown.ViewData["Error"]);
        Assert.IsNull(unknown.ViewData["Message"]);
    }

    // ---- AC11: password length -------------------------------------------------------------

    [TestMethod]
    public async Task Passwords_must_be_at_least_twelve_characters()
    {
        await using var harness = await Harness.CreateAsync(BaseUrl);

        using var scope = harness.Scope.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<NimBusUser>>();

        var shortResult = await users.CreateAsync(new NimBusUser { UserName = "s@example.com", Email = "s@example.com" }, "Abcdefgh123");
        Assert.IsFalse(shortResult.Succeeded);
        Assert.IsTrue(shortResult.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.PasswordTooShort)));

        var user = new NimBusUser { UserName = "ok@example.com", Email = "ok@example.com" };
        Assert.IsTrue((await users.CreateAsync(user, "Abcdefgh1234")).Succeeded);

        var token = await users.GeneratePasswordResetTokenAsync(user);
        var shortReset = await users.ResetPasswordAsync(user, token, "Zyxwvuts987");
        Assert.IsTrue(shortReset.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.PasswordTooShort)));
        Assert.IsTrue((await users.ResetPasswordAsync(user, token, "Zyxwvuts9876")).Succeeded);
    }

    // ---- harness ---------------------------------------------------------------------------

    private static string ExtractLink(string body)
    {
        const string marker = "href='";
        var start = body.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var end = body.IndexOf('\'', start);
        return WebUtility.HtmlDecode(body[start..end]);
    }

    private sealed class Harness : IAsyncDisposable
    {
        public IdentityTestScope Scope { get; private set; } = null!;
        public CapturingEmailSender Mail { get; } = new();
        public CapturingLogger Log { get; } = new();
        public CountingPasswordHasher Hasher { get; } = new();
        public DefaultHttpContext HttpContext { get; private set; } = null!;

        public static async Task<Harness> CreateAsync(string? baseUrl, bool allowRegistration = false)
        {
            var harness = new Harness();
            var scope = IdentityTestScope.Create(
                o =>
                {
                    o.PublicBaseUrl = baseUrl;
                    o.RequireEmailConfirmation = true;
                    o.AllowRegistration = allowRegistration;
                },
                services =>
                {
                    services.Replace(ServiceDescriptor.Transient<IEmailSender>(_ => harness.Mail));
                    services.Replace(ServiceDescriptor.Scoped<IPasswordHasher<NimBusUser>>(_ => harness.Hasher));
                });
            harness.Scope = scope;
            await scope.Services.GetServices<IHostedService>()
                .OfType<Services.IdentityInitializerHostedService>()
                .Single()
                .StartAsync(CancellationToken.None);
            return harness;
        }

        public async Task SeedAsync(string email, bool confirmed)
        {
            using var seed = Scope.Services.CreateScope();
            var users = seed.ServiceProvider.GetRequiredService<UserManager<NimBusUser>>();
            var result = await users.CreateAsync(new NimBusUser { UserName = email, Email = email, EmailConfirmed = confirmed }, Password);
            Assert.IsTrue(result.Succeeded, "harness setup: user seed must succeed");
        }

        public AccountController Controller()
        {
            var services = Scope.Services.CreateScope().ServiceProvider;
            HttpContext = new DefaultHttpContext { RequestServices = services, User = new ClaimsPrincipal(new ClaimsIdentity()) };
            HttpContext.Request.Scheme = "http";
            HttpContext.Request.Host = new HostString(Attacker);
            HttpContext.Request.Headers["X-Forwarded-Host"] = Attacker;
            HttpContext.Request.Headers["X-Forwarded-Proto"] = "http";
            services.GetRequiredService<IHttpContextAccessor>().HttpContext = HttpContext;

            return new AccountController(
                services.GetRequiredService<UserManager<NimBusUser>>(),
                services.GetRequiredService<SignInManager<NimBusUser>>(),
                services.GetRequiredService<IEmailSender>(),
                services.GetRequiredService<NimBusIdentityOptions>(),
                Log)
            {
                ControllerContext = new ControllerContext { HttpContext = HttpContext },
                TempData = new TempDataDictionary(HttpContext, new NoTempDataProvider()),
            };
        }

        public ValueTask DisposeAsync() => Scope.DisposeAsync();
    }

    private sealed class CapturingEmailSender : IEmailSender
    {
        public List<(string To, string Subject, string Body)> Sent { get; } = [];

        public Task SendEmailAsync(string email, string subject, string htmlMessage)
        {
            Sent.Add((email, subject, htmlMessage));
            return Task.CompletedTask;
        }
    }

    private sealed class CountingPasswordHasher : IPasswordHasher<NimBusUser>
    {
        private readonly PasswordHasher<NimBusUser> _inner = new();
        public int VerifyCalls { get; set; }

        public string HashPassword(NimBusUser user, string password) => _inner.HashPassword(user, password);

        public PasswordVerificationResult VerifyHashedPassword(NimBusUser user, string hashedPassword, string providedPassword)
        {
            VerifyCalls++;
            return _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
        }
    }

    private sealed class CapturingLogger : ILogger<AccountController>
    {
        public List<string> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error) Errors.Add(formatter(state, exception));
        }
    }

    private sealed class NoTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();

        public void SaveTempData(HttpContext context, IDictionary<string, object> values)
        {
        }
    }
}

#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Extensions.Identity;
using NimBus.Extensions.Identity.Controllers;
using NimBus.Extensions.Identity.Data;
using NimBus.Extensions.Identity.Services;
using SignInResult = Microsoft.AspNetCore.Identity.SignInResult;

namespace NimBus.Extensions.Identity.Tests;

[TestClass]
public sealed class IdentityLoggingTests
{
    [TestMethod]
    [DataRow("alice@example.com", "a***@example.com")]
    [DataRow("a@example.com", "***@example.com")]
    [DataRow("alice@example.com,bob@example.net", "a***@example.com, b***@example.net")]
    [DataRow("Alice Secret <alice@example.com>; Bob Secret <bob@example.net>", "a***@example.com, b***@example.net")]
    [DataRow("alice@example.com\nbob@example.net", "***")]
    [DataRow("alice@example.com,not-an-email", "***")]
    [DataRow("not-an-email", "***")]
    [DataRow("", "***")]
    [DataRow(null, "***")]
    public void SmtpEmailSender_MaskEmail_RedactsLocalPart(string? input, string expected)
    {
        Assert.AreEqual(expected, SmtpEmailSender.MaskEmail(input));
    }

    [TestMethod]
    public async Task SmtpEmailSender_UnconfiguredHost_TwoRecipients_LogsMaskedRecipientsWithoutRawEmails()
    {
        var logger = new CapturingLogger<SmtpEmailSender>();
        var sender = new SmtpEmailSender(new NimBusIdentityOptions(), logger);

        await sender.SendEmailAsync("alice.secret@example.com,bob.secret@example.net", "Confirm account", "<p>hi</p>");

        var warning = logger.Entries.Single(e => e.Level == LogLevel.Warning);
        Assert.AreEqual("a***@example.com, b***@example.net", warning.GetProperty("MaskedRecipient"));
        Assert.IsFalse(warning.Message.Contains("alice.secret@example.com", StringComparison.Ordinal), "First raw email must not be logged.");
        Assert.IsFalse(warning.Message.Contains("bob.secret@example.net", StringComparison.Ordinal), "Second raw email must not be logged.");
    }

    [TestMethod]
    public async Task AccountController_UnknownEmailLogin_LogsWarningWithStructuredUserIdAndClientIp()
    {
        var logger = new CapturingLogger<AccountController>();
        using var userManager = CreateUserManager(new InMemoryUserStore());
        using var controller = CreateController(userManager, signInManager: null!, logger);

        await controller.Login("unknown.user@example.com", "SuperSecretPassword123!");

        var warning = logger.Entries.Single(e => e.Level == LogLevel.Warning);
        Assert.AreEqual("unknown", warning.GetProperty("UserId"));
        Assert.AreEqual("127.0.0.1", warning.GetProperty("ClientIp"));
        StringAssert.Contains(warning.Message, "unknown account", StringComparison.Ordinal);
        Assert.IsFalse(warning.Message.Contains("unknown.user@example.com", StringComparison.Ordinal));
        Assert.IsFalse(warning.Message.Contains("SuperSecretPassword123!", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task AccountController_EmptyCredentialsLogin_LogsWarningWithUnknownUserIdAndClientIp()
    {
        var logger = new CapturingLogger<AccountController>();
        using var userManager = CreateUserManager(new InMemoryUserStore());
        using var controller = CreateController(userManager, signInManager: null!, logger);

        await controller.Login(string.Empty, string.Empty);

        var warning = logger.Entries.Single(e => e.Level == LogLevel.Warning);
        Assert.AreEqual("unknown", warning.GetProperty("UserId"));
        Assert.AreEqual("127.0.0.1", warning.GetProperty("ClientIp"));
        StringAssert.Contains(warning.Message, "missing credentials", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task AccountController_ForgotPassword_UnknownAccount_StillLogsResetRequest()
    {
        var logger = new CapturingLogger<AccountController>();
        using var userManager = CreateUserManager(new InMemoryUserStore());
        using var controller = CreateController(userManager, signInManager: null!, logger);

        var result = await controller.ForgotPassword("nobody@example.com");

        Assert.IsInstanceOfType<ViewResult>(result);
        var info = logger.Entries.Single(e => e.Level == LogLevel.Information);
        Assert.AreEqual("unknown", info.GetProperty("UserId"));
        Assert.AreEqual("127.0.0.1", info.GetProperty("ClientIp"));
        StringAssert.Contains(info.Message, "Password reset requested", StringComparison.Ordinal);
        Assert.IsFalse(info.Message.Contains("nobody@example.com", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(true, false, LogLevel.Information, "two-factor authentication required")]
    [DataRow(false, true, LogLevel.Warning, "sign-in not allowed")]
    [DataRow(false, false, LogLevel.Warning, "invalid credentials")]
    public async Task AccountController_Login_DistinguishesSignInResultOutcomes(
        bool requiresTwoFactor,
        bool isNotAllowed,
        LogLevel expectedLevel,
        string expectedFragment)
    {
        var user = new NimBusUser { Id = "user-42", UserName = "alice@example.com", Email = "alice@example.com", EmailConfirmed = true };
        var store = new InMemoryUserStore(user);
        var logger = new CapturingLogger<AccountController>();
        using var userManager = CreateUserManager(store);
        var signInResult = requiresTwoFactor
            ? SignInResult.TwoFactorRequired
            : isNotAllowed
                ? SignInResult.NotAllowed
                : SignInResult.Failed;
        var signInManager = new StubSignInManager(userManager, signInResult);
        using var controller = CreateController(userManager, signInManager, logger);

        var result = await controller.Login("alice@example.com", "ValidOrInvalidPassword!");

        Assert.IsInstanceOfType<ViewResult>(result);
        Assert.AreEqual("Invalid email or password.", controller.ViewData["Error"]);
        var entry = logger.Entries.Single();
        Assert.AreEqual(expectedLevel, entry.Level);
        Assert.AreEqual("user-42", entry.GetProperty("UserId"));
        Assert.AreEqual("127.0.0.1", entry.GetProperty("ClientIp"));
        StringAssert.Contains(entry.Message, expectedFragment, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task AccountController_Logout_OnlyLogsSignOutForAuthenticatedPrincipal()
    {
        var logger = new CapturingLogger<AccountController>();
        using var userManager = CreateUserManager(new InMemoryUserStore());
        var signInManager = new StubSignInManager(userManager, SignInResult.Success);
        using var anonymousController = CreateController(userManager, signInManager, logger);

        await anonymousController.Logout();
        Assert.AreEqual(0, logger.Entries.Count, "Anonymous logout must not emit a successful sign-out audit event.");

        using var authenticatedController = CreateController(
            userManager,
            signInManager,
            logger,
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-99")], "Identity.Application")));

        await authenticatedController.Logout();

        var info = logger.Entries.Single(e => e.Level == LogLevel.Information);
        Assert.AreEqual("user-99", info.GetProperty("UserId"));
        Assert.AreEqual("127.0.0.1", info.GetProperty("ClientIp"));
        StringAssert.Contains(info.Message, "User signed out", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task AccountController_ConfirmEmail_LogsClientIpAndUserIdForSuccessAndFailure()
    {
        var user = new NimBusUser { Id = "user-confirm-1", UserName = "alice@example.com", Email = "alice@example.com" };
        var logger = new CapturingLogger<AccountController>();
        using var userManager = CreateUserManager(new InMemoryUserStore(user));
        using var controller = CreateController(userManager, signInManager: null!, logger);

        await controller.ConfirmEmail("user-confirm-1", "invalid-token");
        await controller.ConfirmEmail("user-confirm-1", "valid-token");

        var warning = logger.Entries.Single(e => e.Level == LogLevel.Warning);
        Assert.AreEqual("user-confirm-1", warning.GetProperty("UserId"));
        Assert.AreEqual("127.0.0.1", warning.GetProperty("ClientIp"));
        StringAssert.Contains(warning.Message, "Email confirmation failed", StringComparison.Ordinal);

        var info = logger.Entries.Single(e => e.Level == LogLevel.Information);
        Assert.AreEqual("user-confirm-1", info.GetProperty("UserId"));
        Assert.AreEqual("127.0.0.1", info.GetProperty("ClientIp"));
        StringAssert.Contains(info.Message, "User email confirmed", StringComparison.Ordinal);
    }

    private static UserManager<NimBusUser> CreateUserManager(IUserStore<NimBusUser> store)
    {
        var manager = new UserManager<NimBusUser>(
            store,
            Options.Create(new IdentityOptions()),
            new PasswordHasher<NimBusUser>(),
            [],
            [],
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            services: null!,
            NullLogger<UserManager<NimBusUser>>.Instance);
        manager.RegisterTokenProvider(TokenOptions.DefaultProvider, new StubTokenProvider());
        return manager;
    }

    private sealed class StubTokenProvider : IUserTwoFactorTokenProvider<NimBusUser>
    {
        public Task<bool> CanGenerateTwoFactorTokenAsync(UserManager<NimBusUser> manager, NimBusUser user) => Task.FromResult(false);
        public Task<string> GenerateAsync(string purpose, UserManager<NimBusUser> manager, NimBusUser user) => Task.FromResult("valid-token");
        public Task<bool> ValidateAsync(string purpose, string token, UserManager<NimBusUser> manager, NimBusUser user) =>
            Task.FromResult(string.Equals(token, "valid-token", StringComparison.Ordinal));
    }

    private static AccountController CreateController(
        UserManager<NimBusUser> userManager,
        SignInManager<NimBusUser> signInManager,
        ILogger<AccountController> logger,
        ClaimsPrincipal? principal = null)
    {
        var httpContext = new DefaultHttpContext
        {
            Connection = { RemoteIpAddress = IPAddress.Loopback },
        };
        if (principal is not null)
        {
            httpContext.User = principal;
        }

        return new AccountController(
            userManager,
            signInManager,
            new NoopEmailSender(),
            new NimBusIdentityOptions { RequireEmailConfirmation = false },
            logger)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    private sealed class StubSignInManager(UserManager<NimBusUser> userManager, SignInResult nextResult)
        : SignInManager<NimBusUser>(
            userManager,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new StubClaimsPrincipalFactory(),
            Microsoft.Extensions.Options.Options.Create(new IdentityOptions()),
            NullLogger<SignInManager<NimBusUser>>.Instance,
            new StubAuthenticationSchemeProvider(),
            new DefaultUserConfirmation<NimBusUser>())
    {
        public override Task<SignInResult> PasswordSignInAsync(NimBusUser user, string password, bool isPersistent, bool lockoutOnFailure) =>
            Task.FromResult(nextResult);

        public override Task SignOutAsync() => Task.CompletedTask;
    }

    private sealed class StubClaimsPrincipalFactory : IUserClaimsPrincipalFactory<NimBusUser>
    {
        public Task<ClaimsPrincipal> CreateAsync(NimBusUser user) =>
            Task.FromResult(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id)], "Test")));
    }

    private sealed class StubAuthenticationSchemeProvider : IAuthenticationSchemeProvider
    {
        public Task<IEnumerable<AuthenticationScheme>> GetAllSchemesAsync() => Task.FromResult<IEnumerable<AuthenticationScheme>>([]);
        public Task<AuthenticationScheme?> GetDefaultAuthenticateSchemeAsync() => Task.FromResult<AuthenticationScheme?>(null);
        public Task<AuthenticationScheme?> GetDefaultChallengeSchemeAsync() => Task.FromResult<AuthenticationScheme?>(null);
        public Task<AuthenticationScheme?> GetDefaultForbidSchemeAsync() => Task.FromResult<AuthenticationScheme?>(null);
        public Task<AuthenticationScheme?> GetDefaultSignInSchemeAsync() => Task.FromResult<AuthenticationScheme?>(null);
        public Task<AuthenticationScheme?> GetDefaultSignOutSchemeAsync() => Task.FromResult<AuthenticationScheme?>(null);
        public Task<IEnumerable<AuthenticationScheme>> GetRequestHandlerSchemesAsync() => Task.FromResult<IEnumerable<AuthenticationScheme>>([]);
        public Task<AuthenticationScheme?> GetSchemeAsync(string name) => Task.FromResult<AuthenticationScheme?>(null);
        public void AddScheme(AuthenticationScheme scheme) { }
        public void RemoveScheme(string name) { }
    }

    private sealed class NoopEmailSender : IEmailSender
    {
        public Task SendEmailAsync(string email, string subject, string htmlMessage) => Task.CompletedTask;
    }

    private sealed class InMemoryUserStore(params NimBusUser[] users) : IUserEmailStore<NimBusUser>
    {
        private readonly List<NimBusUser> _users = [.. users];

        public Task<NimBusUser?> FindByEmailAsync(string normalizedEmail, CancellationToken cancellationToken) =>
            Task.FromResult(_users.FirstOrDefault(u => string.Equals(u.Email, normalizedEmail, StringComparison.OrdinalIgnoreCase)));
        public Task<NimBusUser?> FindByIdAsync(string userId, CancellationToken cancellationToken) =>
            Task.FromResult(_users.FirstOrDefault(u => string.Equals(u.Id, userId, StringComparison.Ordinal)));
        public Task<NimBusUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) =>
            Task.FromResult(_users.FirstOrDefault(u => string.Equals(u.UserName, normalizedUserName, StringComparison.OrdinalIgnoreCase)));
        public Task<IdentityResult> CreateAsync(NimBusUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IdentityResult> DeleteAsync(NimBusUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IdentityResult> UpdateAsync(NimBusUser user, CancellationToken cancellationToken) => Task.FromResult(IdentityResult.Success);
        public Task<string?> GetEmailAsync(NimBusUser user, CancellationToken cancellationToken) => Task.FromResult(user.Email);
        public Task<bool> GetEmailConfirmedAsync(NimBusUser user, CancellationToken cancellationToken) => Task.FromResult(user.EmailConfirmed);
        public Task<string?> GetNormalizedEmailAsync(NimBusUser user, CancellationToken cancellationToken) => Task.FromResult(user.NormalizedEmail);
        public Task<string?> GetNormalizedUserNameAsync(NimBusUser user, CancellationToken cancellationToken) => Task.FromResult(user.NormalizedUserName);
        public Task<string> GetUserIdAsync(NimBusUser user, CancellationToken cancellationToken) => Task.FromResult(user.Id);
        public Task<string?> GetUserNameAsync(NimBusUser user, CancellationToken cancellationToken) => Task.FromResult(user.UserName);
        public Task SetEmailAsync(NimBusUser user, string? email, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SetEmailConfirmedAsync(NimBusUser user, bool confirmed, CancellationToken cancellationToken) { user.EmailConfirmed = confirmed; return Task.CompletedTask; }
        public Task SetNormalizedEmailAsync(NimBusUser user, string? normalizedEmail, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SetNormalizedUserNameAsync(NimBusUser user, string? normalizedName, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SetUserNameAsync(NimBusUser user, string? userName, CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed record LogRecord(LogLevel Level, Exception? Exception, string Message, IReadOnlyList<KeyValuePair<string, object?>> Properties)
    {
        public object? GetProperty(string key) => Properties.LastOrDefault(kv => kv.Key == key).Value;
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<LogRecord> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var props = state is IEnumerable<KeyValuePair<string, object?>> pairs ? pairs.ToList() : [];
            Entries.Add(new LogRecord(logLevel, exception, formatter(state, exception), props));
        }
    }
}

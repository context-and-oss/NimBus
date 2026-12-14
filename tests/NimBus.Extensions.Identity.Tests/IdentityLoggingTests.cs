#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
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

namespace NimBus.Extensions.Identity.Tests;

[TestClass]
public sealed class IdentityLoggingTests
{
    [TestMethod]
    [DataRow("alice@example.com", "a***@example.com")]
    [DataRow("a@example.com", "***@example.com")]
    [DataRow("not-an-email", "***")]
    [DataRow("", "***")]
    [DataRow(null, "***")]
    public void SmtpEmailSender_MaskEmail_RedactsLocalPart(string? input, string expected)
    {
        Assert.AreEqual(expected, SmtpEmailSender.MaskEmail(input));
    }

    [TestMethod]
    public async Task SmtpEmailSender_UnconfiguredHost_LogsMaskedRecipientWithoutRawEmail()
    {
        var logger = new CapturingLogger<SmtpEmailSender>();
        var sender = new SmtpEmailSender(new NimBusIdentityOptions(), logger);

        await sender.SendEmailAsync("alice.secret@example.com", "Confirm account", "<p>hi</p>");

        var warning = logger.Entries.Single(e => e.Level == LogLevel.Warning);
        StringAssert.Contains(warning.Message, "a***@example.com", StringComparison.Ordinal);
        Assert.IsFalse(warning.Message.Contains("alice.secret@example.com", StringComparison.Ordinal), "Raw email address must not be logged.");
    }

    [TestMethod]
    public async Task AccountController_UnknownEmailLogin_LogsWarningWithoutSecretsOrRawEmail()
    {
        var logger = new CapturingLogger<AccountController>();
        using var userManager = new UserManager<NimBusUser>(
            new EmptyUserStore(),
            Options.Create(new IdentityOptions()),
            new PasswordHasher<NimBusUser>(),
            [],
            [],
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            services: null!,
            NullLogger<UserManager<NimBusUser>>.Instance);

        using var controller = new AccountController(
            userManager,
            signInManager: null!,
            new NoopEmailSender(),
            new NimBusIdentityOptions(),
            logger)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    Connection = { RemoteIpAddress = IPAddress.Loopback },
                },
            },
        };

        await controller.Login("unknown.user@example.com", "SuperSecretPassword123!");

        var warning = logger.Entries.Single(e => e.Level == LogLevel.Warning);
        StringAssert.Contains(warning.Message, "unknown account", StringComparison.Ordinal);
        StringAssert.Contains(warning.Message, "127.0.0.1", StringComparison.Ordinal);
        Assert.IsFalse(warning.Message.Contains("unknown.user@example.com", StringComparison.Ordinal));
        Assert.IsFalse(warning.Message.Contains("SuperSecretPassword123!", StringComparison.Ordinal));
    }

    private sealed class NoopEmailSender : IEmailSender
    {
        public Task SendEmailAsync(string email, string subject, string htmlMessage) => Task.CompletedTask;
    }

    private sealed class EmptyUserStore : IUserEmailStore<NimBusUser>
    {
        public Task<NimBusUser?> FindByEmailAsync(string normalizedEmail, CancellationToken cancellationToken) => Task.FromResult<NimBusUser?>(null);
        public Task<NimBusUser?> FindByIdAsync(string userId, CancellationToken cancellationToken) => Task.FromResult<NimBusUser?>(null);
        public Task<NimBusUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) => Task.FromResult<NimBusUser?>(null);
        public Task<IdentityResult> CreateAsync(NimBusUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IdentityResult> DeleteAsync(NimBusUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IdentityResult> UpdateAsync(NimBusUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string?> GetEmailAsync(NimBusUser user, CancellationToken cancellationToken) => Task.FromResult(user.Email);
        public Task<bool> GetEmailConfirmedAsync(NimBusUser user, CancellationToken cancellationToken) => Task.FromResult(user.EmailConfirmed);
        public Task<string?> GetNormalizedEmailAsync(NimBusUser user, CancellationToken cancellationToken) => Task.FromResult(user.NormalizedEmail);
        public Task<string?> GetNormalizedUserNameAsync(NimBusUser user, CancellationToken cancellationToken) => Task.FromResult(user.NormalizedUserName);
        public Task<string> GetUserIdAsync(NimBusUser user, CancellationToken cancellationToken) => Task.FromResult(user.Id);
        public Task<string?> GetUserNameAsync(NimBusUser user, CancellationToken cancellationToken) => Task.FromResult(user.UserName);
        public Task SetEmailAsync(NimBusUser user, string? email, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SetEmailConfirmedAsync(NimBusUser user, bool confirmed, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SetNormalizedEmailAsync(NimBusUser user, string? normalizedEmail, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SetNormalizedUserNameAsync(NimBusUser user, string? normalizedName, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SetUserNameAsync(NimBusUser user, string? userName, CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, exception, formatter(state, exception)));
    }
}

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NimBus.Extensions.Identity.Data;
using System.Text.Encodings.Web;

namespace NimBus.Extensions.Identity.Controllers;

[Route("account")]
[AllowAnonymous]
public partial class AccountController : Controller
{
    private readonly UserManager<NimBusUser> _userManager;
    private readonly SignInManager<NimBusUser> _signInManager;
    private readonly IEmailSender _emailSender;
    private readonly NimBusIdentityOptions _options;
    private readonly ILogger<AccountController> _logger;

    // A hash of a random password in the default hasher's format. An unknown email is verified
    // against it so that a login for a missing account costs about as much as a wrong password.
    private static readonly Lazy<string> DummyPasswordHash = new(
        () => new PasswordHasher<NimBusUser>().HashPassword(new NimBusUser(), Guid.NewGuid().ToString("N")));

    /// <summary>Creates the controller without a logger.</summary>
    [Obsolete("Use the constructor that takes an ILogger<AccountController>. This overload logs nothing and will be removed in the next major version.")]
    public AccountController(
        UserManager<NimBusUser> userManager,
        SignInManager<NimBusUser> signInManager,
        IEmailSender emailSender,
        NimBusIdentityOptions options)
        : this(userManager, signInManager, emailSender, options, NullLogger<AccountController>.Instance)
    {
    }

    /// <summary>Creates the controller.</summary>
    [ActivatorUtilitiesConstructor]
    public AccountController(
        UserManager<NimBusUser> userManager,
        SignInManager<NimBusUser> signInManager,
        IEmailSender emailSender,
        NimBusIdentityOptions options,
        ILogger<AccountController> logger)
    {
        _userManager = userManager;
        _signInManager = signInManager;
        _emailSender = emailSender;
        _options = options;
        _logger = logger;
    }

    [HttpGet("login")]
    public IActionResult Login(string? returnUrl = null)
    {
        ViewData["ReturnUrl"] = returnUrl ?? "/";
        ViewData["EnableEntraId"] = _options.EnableEntraIdLogin;
        ViewData["AllowRegistration"] = _options.AllowRegistration;
        return View();
    }

    [HttpPost("login")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(string email, string password, bool rememberMe = false, string? returnUrl = null)
    {
        returnUrl ??= "/";
        ViewData["ReturnUrl"] = returnUrl;
        ViewData["EnableEntraId"] = _options.EnableEntraIdLogin;
        ViewData["AllowRegistration"] = _options.AllowRegistration;

        if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(password))
        {
            LogLoginMissingCredentials(_logger, "unknown", ClientIp());
            ViewData["Error"] = "Email and password are required.";
            return View();
        }

        // Every failure below answers "Invalid email or password." so the response does not
        // reveal whether the account exists or is confirmed (security review M5).
        var user = await _userManager.FindByEmailAsync(email);
        if (user == null)
        {
            _userManager.PasswordHasher.VerifyHashedPassword(new NimBusUser(), DummyPasswordHash.Value, password);
            LogLoginUnknownAccount(_logger, "unknown", ClientIp());
            ViewData["Error"] = "Invalid email or password.";
            return View();
        }

        if (_options.RequireEmailConfirmation && !await _userManager.IsEmailConfirmedAsync(user))
        {
            // SignInManager refuses an unconfirmed user before it checks the password, so the
            // password is checked here, counting failures towards lockout as sign-in does.
            if (await _userManager.IsLockedOutAsync(user))
            {
                LogLoginLockedOut(_logger, user.Id, ClientIp());
                ViewData["Error"] = "Account locked. Try again in 15 minutes.";
                return View();
            }

            if (!await _userManager.CheckPasswordAsync(user, password))
            {
                if (_userManager.SupportsUserLockout && await _userManager.GetLockoutEnabledAsync(user))
                    await _userManager.AccessFailedAsync(user);

                var lockedOut = await _userManager.IsLockedOutAsync(user);
                LogLoginUnconfirmedFailed(_logger, user.Id, lockedOut, ClientIp());
                ViewData["Error"] = lockedOut
                    ? "Account locked. Try again in 15 minutes."
                    : "Invalid email or password.";
                return View();
            }

            LogLoginEmailNotConfirmed(_logger, user.Id, ClientIp());
            ViewData["Error"] = "Please confirm your email before signing in.";
            return View();
        }

        var result = await _signInManager.PasswordSignInAsync(user, password, isPersistent: rememberMe, lockoutOnFailure: true);
        if (result.Succeeded)
        {
            LogLoginSucceeded(_logger, user.Id, ClientIp());
            return LocalRedirect(returnUrl);
        }

        if (result.IsLockedOut)
        {
            LogLoginLockedOut(_logger, user.Id, ClientIp());
            ViewData["Error"] = "Account locked. Try again in 15 minutes.";
        }
        else if (result.RequiresTwoFactor)
        {
            LogLoginRequiresTwoFactor(_logger, user.Id, ClientIp());
            ViewData["Error"] = "Invalid email or password.";
        }
        else if (result.IsNotAllowed)
        {
            LogLoginNotAllowed(_logger, user.Id, ClientIp());
            ViewData["Error"] = "Invalid email or password.";
        }
        else
        {
            LogLoginFailed(_logger, user.Id, ClientIp());
            ViewData["Error"] = "Invalid email or password.";
        }

        return View();
    }

    [HttpGet("register")]
    public IActionResult Register()
    {
        if (!_options.AllowRegistration) return NotFound();
        return View();
    }

    [HttpPost("register")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Register(string email, string displayName, string password, string confirmPassword)
    {
        if (!_options.AllowRegistration) return NotFound();
        if (password != confirmPassword)
        {
            ViewData["Error"] = "Passwords do not match.";
            return View();
        }

        var user = new NimBusUser
        {
            UserName = email,
            Email = email,
            DisplayName = displayName
        };

        var result = await _userManager.CreateAsync(user, password);
        if (!result.Succeeded)
        {
            ViewData["Error"] = string.Join(" ", result.Errors.Select(e => e.Description));
            return View();
        }

        LogUserRegistered(_logger, user.Id, _options.RequireEmailConfirmation, ClientIp());

        if (_options.RequireEmailConfirmation)
        {
            if (TryGetPublicBaseUrl("confirm-email", out var baseUrl))
            {
                var token = await _userManager.GenerateEmailConfirmationTokenAsync(user);
                var callbackUrl = IdentityEmailLinks.Build(baseUrl, "/account/confirm-email",
                    [new("userId", user.Id), new("token", token)]);

                await _emailSender.SendEmailAsync(email, "Confirm your NimBus account",
                    $"Please confirm your account by <a href='{HtmlEncoder.Default.Encode(callbackUrl)}'>clicking here</a>.");
            }

            ViewData["Message"] = "Registration successful. Please check your email to confirm your account.";
            return View("ConfirmEmail");
        }

        await _signInManager.SignInAsync(user, isPersistent: true);
        return LocalRedirect("/");
    }

    [HttpGet("confirm-email")]
    public async Task<IActionResult> ConfirmEmail(string? userId, string? token)
    {
        if (userId == null || token == null)
        {
            ViewData["Message"] = "Invalid confirmation link.";
            return View();
        }

        var user = await _userManager.FindByIdAsync(userId);
        if (user == null)
        {
            ViewData["Message"] = "User not found.";
            return View();
        }

        var result = await _userManager.ConfirmEmailAsync(user, token);
        if (result.Succeeded)
            LogEmailConfirmed(_logger, user.Id, ClientIp());
        else
            LogEmailConfirmationFailed(_logger, user.Id, ClientIp());

        ViewData["Message"] = result.Succeeded
            ? "Email confirmed. You can now sign in."
            : "Error confirming email. The link may have expired.";

        return View();
    }

    [HttpGet("forgot-password")]
    public IActionResult ForgotPassword() => View();

    [HttpPost("forgot-password")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ForgotPassword(string email)
    {
        var user = await _userManager.FindByEmailAsync(email);
        LogPasswordResetRequested(_logger, user?.Id ?? "unknown", ClientIp());

        if (user != null && await _userManager.IsEmailConfirmedAsync(user)
            && TryGetPublicBaseUrl("password-reset", out var baseUrl))
        {
            var token = await _userManager.GeneratePasswordResetTokenAsync(user);
            var callbackUrl = IdentityEmailLinks.Build(baseUrl, "/account/reset-password", [new("token", token)]);

            await _emailSender.SendEmailAsync(email, "Reset your NimBus password",
                $"Reset your password by <a href='{HtmlEncoder.Default.Encode(callbackUrl)}'>clicking here</a>.");
        }

        // Always show success to prevent email enumeration
        ViewData["Message"] = "If an account with that email exists, a reset link has been sent.";
        return View();
    }

    [HttpGet("reset-password")]
    public IActionResult ResetPassword(string? token)
    {
        if (token == null)
            return RedirectToAction("Login");

        ViewData["Token"] = token;
        return View();
    }

    [HttpPost("reset-password")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetPassword(string email, string token, string password, string confirmPassword)
    {
        if (password != confirmPassword)
        {
            ViewData["Error"] = "Passwords do not match.";
            ViewData["Token"] = token;
            return View();
        }

        // An unknown email gets the same answer as a known email with an invalid token, so the
        // form cannot be used to test whether an account exists (security review M5).
        var user = await _userManager.FindByEmailAsync(email);
        var result = user == null
            ? IdentityResult.Failed(_userManager.ErrorDescriber.InvalidToken())
            : await _userManager.ResetPasswordAsync(user, token, password);
        if (result.Succeeded)
        {
            LogPasswordResetSucceeded(_logger, user!.Id, ClientIp());
            ViewData["Message"] = "Password has been reset. You can now sign in.";
            return View("ConfirmEmail");
        }

        LogPasswordResetFailed(_logger, user?.Id ?? "unknown", ClientIp());
        ViewData["Error"] = string.Join(" ", result.Errors.Select(e => e.Description));
        ViewData["Token"] = token;
        return View();
    }

    private bool TryGetPublicBaseUrl(string linkKind, out string baseUrl)
    {
        baseUrl = _options.PublicBaseUrl ?? string.Empty;
        if (IdentityEmailLinks.IsConfigured(baseUrl))
            return true;

        LogPublicBaseUrlNotConfigured(_logger, linkKind, IdentityEmailLinks.ConfigurationKey);
        return false;
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "Not sending the {LinkKind} email: {ConfigurationKey} is not configured. Set it to the public URL of this site; links are never built from the request's Host header.")]
    private static partial void LogPublicBaseUrlNotConfigured(ILogger logger, string linkKind, string configurationKey);

    [HttpPost("logout")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        var wasAuthenticated = User?.Identity?.IsAuthenticated == true;
        var userId = wasAuthenticated ? _userManager.GetUserId(User!) : null;
        await _signInManager.SignOutAsync();
        if (wasAuthenticated)
        {
            LogUserSignedOut(_logger, userId ?? "unknown", ClientIp());
        }

        return LocalRedirect("/account/login");
    }

    private string ClientIp() =>
        HttpContext?.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    [LoggerMessage(Level = LogLevel.Warning, Message = "Authentication failed: missing credentials. UserId:{UserId}, ClientIp:{ClientIp}")]
    private static partial void LogLoginMissingCredentials(ILogger logger, string userId, string clientIp);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Authentication failed: unknown account. UserId:{UserId}, ClientIp:{ClientIp}")]
    private static partial void LogLoginUnknownAccount(ILogger logger, string userId, string clientIp);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Authentication refused: account locked out. UserId:{UserId}, ClientIp:{ClientIp}")]
    private static partial void LogLoginLockedOut(ILogger logger, string userId, string clientIp);

    [LoggerMessage(Level = LogLevel.Information, Message = "Authentication challenged: two-factor authentication required. UserId:{UserId}, ClientIp:{ClientIp}")]
    private static partial void LogLoginRequiresTwoFactor(ILogger logger, string userId, string clientIp);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Authentication refused: sign-in not allowed. UserId:{UserId}, ClientIp:{ClientIp}")]
    private static partial void LogLoginNotAllowed(ILogger logger, string userId, string clientIp);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Authentication failed: invalid credentials for unconfirmed account. UserId:{UserId}, LockedOut:{LockedOut}, ClientIp:{ClientIp}")]
    private static partial void LogLoginUnconfirmedFailed(ILogger logger, string userId, bool lockedOut, string clientIp);

    [LoggerMessage(Level = LogLevel.Information, Message = "Authentication refused: email not confirmed. UserId:{UserId}, ClientIp:{ClientIp}")]
    private static partial void LogLoginEmailNotConfirmed(ILogger logger, string userId, string clientIp);

    [LoggerMessage(Level = LogLevel.Information, Message = "User signed in. UserId:{UserId}, ClientIp:{ClientIp}")]
    private static partial void LogLoginSucceeded(ILogger logger, string userId, string clientIp);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Authentication failed: invalid credentials. UserId:{UserId}, ClientIp:{ClientIp}")]
    private static partial void LogLoginFailed(ILogger logger, string userId, string clientIp);

    [LoggerMessage(Level = LogLevel.Information, Message = "User registered. UserId:{UserId}, RequireEmailConfirmation:{RequireEmailConfirmation}, ClientIp:{ClientIp}")]
    private static partial void LogUserRegistered(ILogger logger, string userId, bool requireEmailConfirmation, string clientIp);

    [LoggerMessage(Level = LogLevel.Information, Message = "User email confirmed. UserId:{UserId}, ClientIp:{ClientIp}")]
    private static partial void LogEmailConfirmed(ILogger logger, string userId, string clientIp);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Email confirmation failed. UserId:{UserId}, ClientIp:{ClientIp}")]
    private static partial void LogEmailConfirmationFailed(ILogger logger, string userId, string clientIp);

    [LoggerMessage(Level = LogLevel.Information, Message = "Password reset requested. UserId:{UserId}, ClientIp:{ClientIp}")]
    private static partial void LogPasswordResetRequested(ILogger logger, string userId, string clientIp);

    [LoggerMessage(Level = LogLevel.Information, Message = "Password reset succeeded. UserId:{UserId}, ClientIp:{ClientIp}")]
    private static partial void LogPasswordResetSucceeded(ILogger logger, string userId, string clientIp);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Password reset failed. UserId:{UserId}, ClientIp:{ClientIp}")]
    private static partial void LogPasswordResetFailed(ILogger logger, string userId, string clientIp);

    [LoggerMessage(Level = LogLevel.Information, Message = "User signed out. UserId:{UserId}, ClientIp:{ClientIp}")]
    private static partial void LogUserSignedOut(ILogger logger, string userId, string clientIp);
}

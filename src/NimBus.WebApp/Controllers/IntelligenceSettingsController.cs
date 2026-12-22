using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NimBus.MessageStore;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.IntegrationIntelligence;

namespace NimBus.WebApp.Controllers;

/// <summary>Site-owner-only configuration of optional failure intelligence.</summary>
[ApiController]
[Authorize]
[ApiExplorerSettings(IgnoreApi = true)]
[Route("api/v1/admin/failure-intelligence")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed partial class IntelligenceSettingsController : ControllerBase
{
    private readonly IEndpointAuthorizationService authorization;
    private readonly IAuditLogService audit;
    private readonly IIntelligenceSettingsStore store;
    private readonly IntelligenceSettingsSnapshot snapshot;
    private readonly IAntiforgery antiforgery;
    private readonly ILogger _logger;

    /// <summary>Creates the intelligence settings controller.</summary>
    public IntelligenceSettingsController(
        IEndpointAuthorizationService authorization,
        IAuditLogService audit,
        IIntelligenceSettingsStore store,
        IntelligenceSettingsSnapshot snapshot,
        IAntiforgery antiforgery)
        : this(authorization, audit, store, snapshot, antiforgery, NullLogger<IntelligenceSettingsController>.Instance)
    {
    }

    /// <summary>Creates the intelligence settings controller with diagnostic logging.</summary>
    [ActivatorUtilitiesConstructor]
    public IntelligenceSettingsController(
        IEndpointAuthorizationService authorization,
        IAuditLogService audit,
        IIntelligenceSettingsStore store,
        IntelligenceSettingsSnapshot snapshot,
        IAntiforgery antiforgery,
        ILogger<IntelligenceSettingsController>? logger)
    {
        this.authorization = authorization;
        this.audit = audit;
        this.store = store;
        this.snapshot = snapshot;
        this.antiforgery = antiforgery;
        _logger = logger ?? NullLogger<IntelligenceSettingsController>.Instance;
    }

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        if (!await authorization.HasRoleAsync(AccessRole.Owner)) return StatusCode(403);
        try
        {
            var saved = await store.ReadAsync(cancellationToken);
            return Ok(State(saved, antiforgery.GetAndStoreTokens(HttpContext).RequestToken));
        }
        catch (Exception ex)
        {
            LogReadSettingsFailed(_logger, ex);
            return StatusCode(503, new { code = "SettingsUnavailable" });
        }
    }

    [HttpPut]
    [RequestSizeLimit(32768)]
    public async Task<IActionResult> Put([FromBody] SaveIntelligenceSettings request, CancellationToken cancellationToken)
    {
        var outcome = "Rejected";
        var denied = false;
        try
        {
            if (!await authorization.HasRoleAsync(AccessRole.Owner))
            {
                denied = true;
                return StatusCode(403);
            }
            try { await antiforgery.ValidateRequestAsync(HttpContext); }
            catch (AntiforgeryValidationException) { return BadRequest(new { code = "InvalidAntiforgeryToken" }); }
            if (request.Settings is null || (request.Revision != "none" && !Guid.TryParse(request.Revision, out _)))
                return BadRequest(new { code = "InvalidSettings" });
            var errors = request.Settings.Validate();
            if (errors.Count != 0) return BadRequest(new { code = "InvalidSettings", errors });
            if (request.Settings.IncludeEventPayload && !request.PayloadSharingAcknowledged)
                return BadRequest(new { code = "PayloadConsentRequired" });

            var document = new IntelligenceSettingsDocument(request.Settings, Guid.NewGuid().ToString("D"));
            if (!await store.TrySaveAsync(document, request.Revision, cancellationToken))
            {
                outcome = "Conflict";
                return Conflict(new { code = "SettingsConflict" });
            }
            outcome = "Saved";
            return Ok(State(document, antiforgery.GetAndStoreTokens(HttpContext).RequestToken));
        }
        catch (Exception ex)
        {
            outcome = "Unavailable";
            LogSaveSettingsFailed(_logger, ex);
            return StatusCode(503, new { code = "SettingsUnavailable" });
        }
        finally
        {
            using var auditTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await audit.LogAuditAsync(MessageAuditType.UpdateIntelligenceSettings, HttpContext, denied,
                    data: "{\"outcome\":\"" + outcome + "\"}", cancellationToken: auditTimeout.Token).WaitAsync(auditTimeout.Token);
            }
            catch (Exception ex)
            {
                // Audit is best-effort; never retry a committed settings write.
                LogSettingsAuditFailed(_logger, ex, outcome);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to read failure intelligence settings; returning 503.")]
    private static partial void LogReadSettingsFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to save failure intelligence settings; returning 503.")]
    private static partial void LogSaveSettingsFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to record audit entry for failure intelligence settings update (Outcome:{Outcome}).")]
    private static partial void LogSettingsAuditFailed(ILogger logger, Exception exception, string outcome);

    private object State(IntelligenceSettingsDocument? saved, string? csrfToken) => new
    {
        active = snapshot.Active, saved = saved?.Settings ?? snapshot.Active,
        revision = saved?.Revision ?? "none", activeRevision = snapshot.Revision,
        restartRequired = snapshot.Revision != (saved?.Revision ?? "none"),
        startupLoadFailed = snapshot.LoadFailed,
        csrfToken,
    };
}

/// <summary>
/// A complete conditional settings update and explicit payload-sharing consent. Unknown members,
/// such as the <c>apiKey</c> of the provider removed in v5.0.0, are rejected.
/// </summary>
[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed class SaveIntelligenceSettings
{
    [System.Text.Json.Serialization.JsonRequired]
    public IntelligenceAdminSettings? Settings { get; set; }
    [System.Text.Json.Serialization.JsonRequired]
    public string Revision { get; set; } = string.Empty;
    [System.Text.Json.Serialization.JsonRequired]
    public bool PayloadSharingAcknowledged { get; set; }
}

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace NimBus.Extensions.IntegrationIntelligence.Controllers;

/// <summary>Returns feature capability for a specific endpoint.</summary>
[ApiController]
[Authorize]
[Route("api/integration-intelligence/status")]
public sealed partial class IntegrationIntelligenceStatusController : ControllerBase
{
    private readonly IntegrationIntelligenceStatusService _status;
    private readonly ILogger<IntegrationIntelligenceStatusController> _logger;

    /// <summary>Creates the status controller.</summary>
    public IntegrationIntelligenceStatusController(IntegrationIntelligenceStatusService status)
        : this(status, NullLogger<IntegrationIntelligenceStatusController>.Instance)
    {
    }

    /// <summary>Creates the status controller with diagnostic logging.</summary>
    [ActivatorUtilitiesConstructor]
    public IntegrationIntelligenceStatusController(
        IntegrationIntelligenceStatusService status,
        ILogger<IntegrationIntelligenceStatusController>? logger)
    {
        _status = status;
        _logger = logger ?? NullLogger<IntegrationIntelligenceStatusController>.Instance;
    }

    /// <summary>Gets capability for an endpoint.</summary>
    [HttpGet]
    public async Task<IActionResult> GetStatus([FromQuery] string? endpointId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(endpointId)) return BadRequest(new { code = "EndpointRequired" });
        try
        {
            var status = await _status.GetAsync(endpointId, cancellationToken).ConfigureAwait(false);
            return status is null ? NotFound(new { code = "EndpointNotFound" }) : Ok(status);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ClassificationServiceException exception)
        {
            return StatusCode(exception.StatusCode, new { code = exception.Code });
        }
        catch (Exception exception)
        {
            LogStatusUnavailable(_logger, exception, SanitizeForLog(endpointId));
            return StatusCode(503, new { code = "ClassificationUnavailable" });
        }
    }

    private static string SanitizeForLog(string value) =>
        value.Replace('\r', ' ').Replace('\n', ' ');

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to load integration intelligence status for endpoint {EndpointId}; returning 503.")]
    private static partial void LogStatusUnavailable(ILogger logger, Exception exception, string endpointId);
}

/// <summary>
/// Serves saved classification results. Available whenever classification storage is readable,
/// including read-only mode. Agents record new results over MCP.
/// </summary>
[ApiController]
[Authorize]
[Route("api/integration-intelligence/failures/{eventId}/{messageId}/classification")]
public sealed class IntegrationIntelligenceReadController : ControllerBase
{
    private readonly FailureClassificationReader _reader;
    private readonly ILogger<IntegrationIntelligenceReadController> _logger;

    /// <summary>Creates the read controller.</summary>
    public IntegrationIntelligenceReadController(FailureClassificationReader reader)
        : this(reader, NullLogger<IntegrationIntelligenceReadController>.Instance)
    {
    }

    /// <summary>Creates the read controller with diagnostic logging.</summary>
    [ActivatorUtilitiesConstructor]
    public IntegrationIntelligenceReadController(
        FailureClassificationReader reader,
        ILogger<IntegrationIntelligenceReadController>? logger)
    {
        _reader = reader;
        _logger = logger ?? NullLogger<IntegrationIntelligenceReadController>.Instance;
    }

    /// <summary>Returns the latest classification.</summary>
    [HttpGet]
    public async Task<IActionResult> GetClassification(string eventId, string messageId, CancellationToken cancellationToken)
        => await ClassificationResults.ExecuteAsync(
            () => _reader.GetLatestAsync(eventId, messageId, cancellationToken),
            _logger,
            "GetClassification",
            eventId,
            messageId,
            cancellationToken).ConfigureAwait(false);

    /// <summary>Returns all classification revisions.</summary>
    [HttpGet("history")]
    public async Task<IActionResult> GetHistory(string eventId, string messageId, CancellationToken cancellationToken)
        => await ClassificationResults.ExecuteAsync(
            () => _reader.GetHistoryAsync(eventId, messageId, cancellationToken),
            _logger,
            "GetHistory",
            eventId,
            messageId,
            cancellationToken).ConfigureAwait(false);
}

/// <summary>Maps classification outcomes to the routes' stable error bodies.</summary>
internal static partial class ClassificationResults
{
    internal static async Task<IActionResult> ExecuteAsync<T>(
        Func<Task<T>> action,
        ILogger logger,
        string operation,
        string eventId,
        string messageId,
        CancellationToken cancellationToken)
    {
        try
        {
            var value = await action().ConfigureAwait(false);
            return value is null ? new NotFoundObjectResult(new { code = "ClassificationNotFound" }) : new OkObjectResult(value);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ClassificationServiceException exception)
        {
            return new ObjectResult(new { code = exception.Code }) { StatusCode = exception.StatusCode };
        }
        catch (Exception exception)
        {
            LogClassificationReadUnavailable(logger, exception, operation, SanitizeForLog(eventId), SanitizeForLog(messageId));
            return new ObjectResult(new { code = "ClassificationUnavailable" }) { StatusCode = 503 };
        }
    }

    private static string SanitizeForLog(string value) =>
        value.Replace('\r', ' ').Replace('\n', ' ');

    [LoggerMessage(Level = LogLevel.Error, Message = "Integration intelligence {Operation} failed for EventId:{EventId}, MessageId:{MessageId}; returning 503.")]
    private static partial void LogClassificationReadUnavailable(ILogger logger, Exception exception, string operation, string eventId, string messageId);
}

using System.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace NimBus.Agents.Internal;

/// <summary>
/// The generic hosted loop driving an <see cref="IAgentHandler{TInput}"/>: subscribe (best-effort)
/// → define outputs (once) → receive → deserialize → handle → publish → settle. Per-message logic
/// is in <see cref="ProcessNextAsync"/> so it is unit-testable against a fake gateway/handler.
/// </summary>
/// <typeparam name="TInput">The deserialized source-event payload type.</typeparam>
internal sealed partial class AgentLoopWorker<TInput> : BackgroundService
{
    private readonly IAgentBusGateway _bus;
    private readonly IAgentHandler<TInput> _handler;
    private readonly AgentOptions _options;
    private readonly ILogger<AgentLoopWorker<TInput>> _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;

    // Guards DefineEventTypeAsync so the (idempotent) output schema definitions are attempted once.
    private bool _outputsDefined;

    public AgentLoopWorker(IAgentBusGateway bus, IAgentHandler<TInput> handler, AgentOptions options, ILogger<AgentLoopWorker<TInput>> logger)
        : this(bus, handler, options, logger, delayAsync: null)
    {
    }

    internal AgentLoopWorker(
        IAgentBusGateway bus,
        IAgentHandler<TInput> handler,
        AgentOptions options,
        ILogger<AgentLoopWorker<TInput>> logger,
        Func<TimeSpan, CancellationToken, Task>? delayAsync)
    {
        _bus = bus;
        _handler = handler;
        _options = options;
        _logger = logger;
        _delayAsync = delayAsync ?? (static (delay, ct) => Task.Delay(delay, ct));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var source = _options.SourceEventTypeId!;

        // Register interest so receive is server-side filtered. Best-effort: receive still works
        // because it passes the type explicitly.
        try
        {
            await _bus.SubscribeAsync(source, stoppingToken).ConfigureAwait(false);
            LogSubscribedTo(_logger, source);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            LogSubscribeToFailed(_logger, ex, source);
        }

        var consecutiveErrors = 0;
        HttpStatusCode? lastAuthFailureStatus = null;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var processed = await ProcessNextAsync(stoppingToken).ConfigureAwait(false);
                consecutiveErrors = 0;
                lastAuthFailureStatus = null;
                if (!processed)
                {
                    // Nothing parked: back off briefly so an idle agent doesn't poll the receive
                    // endpoint back-to-back. A successful receive skips this and loops immediately.
                    await _delayAsync(_options.IdleBackoff, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                TimeSpan delay;
                if (IsAuthFailure(ex, out var authStatus))
                {
                    delay = _options.AuthErrorBackoff > TimeSpan.Zero ? _options.AuthErrorBackoff : TimeSpan.Zero;
                    if (lastAuthFailureStatus != authStatus)
                    {
                        LogAgentAuthFailed(_logger, ex, (int)authStatus, delay);
                        lastAuthFailureStatus = authStatus;
                    }
                    else
                    {
                        LogAgentAuthStillFailing(_logger, (int)authStatus, delay);
                    }
                }
                else
                {
                    lastAuthFailureStatus = null;
                    consecutiveErrors++;
                    delay = ComputeErrorBackoff(consecutiveErrors, _options.ErrorBackoff, _options.MaxErrorBackoff);
                    LogAgentLoopIterationFailed(_logger, ex, consecutiveErrors, delay);
                }

                try { await _delayAsync(delay, stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
    }

    internal static bool IsAuthFailure(Exception exception, out HttpStatusCode statusCode)
    {
        if (exception is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } httpEx)
        {
            statusCode = httpEx.StatusCode.Value;
            return true;
        }

        statusCode = default;
        return false;
    }

    internal static TimeSpan ComputeErrorBackoff(int consecutiveErrors, TimeSpan baseBackoff, TimeSpan maxBackoff)
    {
        if (baseBackoff <= TimeSpan.Zero)
            return TimeSpan.Zero;

        var effectiveMax = maxBackoff >= baseBackoff ? maxBackoff : baseBackoff;
        if (consecutiveErrors <= 1)
            return baseBackoff;

        var exponent = Math.Min(consecutiveErrors - 1, 30);
        var scaledMs = baseBackoff.TotalMilliseconds * Math.Pow(2, exponent);
        if (scaledMs >= effectiveMax.TotalMilliseconds || double.IsInfinity(scaledMs) || double.IsNaN(scaledMs))
            return effectiveMax;

        return TimeSpan.FromMilliseconds(scaledMs);
    }

    /// <summary>
    /// Runs one receive → handle → publish → settle cycle. Returns <c>true</c> if a message was
    /// processed, <c>false</c> if none was parked.
    /// </summary>
    internal async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        var msg = await _bus.ReceiveAsync(_options.SourceEventTypeId, _options.ReceiveWaitSeconds, ct).ConfigureAwait(false);
        if (msg is null)
            return false;

        LogReceivedEventOnSession(_logger, msg.EventTypeId, msg.Coordinates.EventId, msg.Coordinates.SessionId);

        await EnsureOutputsDefinedAsync(ct).ConfigureAwait(false);

        TInput input;
        try
        {
            input = JsonConvert.DeserializeObject<TInput>(msg.Payload)
                ?? throw new InvalidOperationException($"{msg.EventTypeId} payload deserialized to null.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Poison message: this payload will never deserialize, so retrying forever is pointless.
            // Settle it as failed (with a clear error) to remove it from the parked queue.
            LogCouldNotDeserialize(_logger, ex, msg.EventTypeId, typeof(TInput).Name, msg.Coordinates.EventId);
            await SettleAsync(
                msg.Coordinates,
                AgentResult.Fail($"Could not deserialize payload into {typeof(TInput).Name}: {ex.Message}", "DeserializeError"),
                ct).ConfigureAwait(false);
            return true;
        }

        var context = new AgentContext<TInput>
        {
            Input = input,
            RawPayload = msg.Payload,
            EventTypeId = msg.EventTypeId,
            Coordinates = msg.Coordinates,
        };

        var result = await _handler.HandleAsync(context, ct).ConfigureAwait(false);

        // Publish everything first; if any publish throws, the exception propagates BEFORE settle,
        // so the handoff stays parked rather than being marked done with missing output.
        foreach (var publish in result.Publishes)
        {
            var sessionId = publish.SessionId ?? msg.Coordinates.SessionId;
            await _bus.PublishAsync(publish.EventTypeId, publish.Payload, sessionId, ct).ConfigureAwait(false);
            LogPublishedOnSession(_logger, publish.EventTypeId, sessionId);
        }

        await SettleAsync(msg.Coordinates, result, ct).ConfigureAwait(false);
        return true;
    }

    private async Task SettleAsync(HandoffCoordinates coordinates, AgentResult result, CancellationToken ct)
    {
        try
        {
            await _bus.SettleAsync(coordinates, result.IsSuccess, result.Result, result.ErrorText, result.ErrorType, ct).ConfigureAwait(false);
            LogSettledHandoff(_logger, coordinates.EventId, result.IsSuccess ? "complete" : "fail");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
        {
            // At-least-once: a concurrent receive already settled this handoff, so the
            // Pending+Handoff guard returns 400. Safe to ignore.
            LogSettleForHandoffReturned400(_logger, coordinates.EventId);
        }
    }

    private async Task EnsureOutputsDefinedAsync(CancellationToken ct)
    {
        if (_outputsDefined)
            return;

        foreach (var output in _options.Outputs)
        {
            await _bus.DefineEventTypeAsync(output.EventTypeId, output.JsonSchema, output.Name, output.Description, output.SessionKeyPath, ct).ConfigureAwait(false);
            LogEnsuredEventTypeIsDefined(_logger, output.EventTypeId);
        }

        _outputsDefined = true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Subscribed to {EventTypeId}.")]
    private static partial void LogSubscribedTo(ILogger logger, string eventTypeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Subscribe to {EventTypeId} failed; continuing with explicit-type receive.")]
    private static partial void LogSubscribeToFailed(ILogger logger, Exception exception, string eventTypeId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Agent loop iteration failed (consecutive errors: {ConsecutiveErrors}); backing off for {Backoff} before retry.")]
    private static partial void LogAgentLoopIterationFailed(ILogger logger, Exception exception, int consecutiveErrors, TimeSpan backoff);

    [LoggerMessage(Level = LogLevel.Error, Message = "Agent authentication/authorization failed (HTTP {StatusCode}); backing off for {Backoff} before retry.")]
    private static partial void LogAgentAuthFailed(ILogger logger, Exception exception, int statusCode, TimeSpan backoff);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent authentication/authorization still failing (HTTP {StatusCode}); backing off for {Backoff} before retry.")]
    private static partial void LogAgentAuthStillFailing(ILogger logger, int statusCode, TimeSpan backoff);

    [LoggerMessage(Level = LogLevel.Information, Message = "Received {EventTypeId} event {EventId} on session {SessionId}.")]
    private static partial void LogReceivedEventOnSession(ILogger logger, string eventTypeId, string eventId, string sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not deserialize {EventTypeId} into {Type}; settling handoff {EventId} as failed (poison message).")]
    private static partial void LogCouldNotDeserialize(ILogger logger, Exception exception, string eventTypeId, string type, string eventId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Published {EventTypeId} on session {SessionId}.")]
    private static partial void LogPublishedOnSession(ILogger logger, string eventTypeId, string sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Settled handoff {EventId} as {Outcome}.")]
    private static partial void LogSettledHandoff(ILogger logger, string eventId, string outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Settle for handoff {EventId} returned 400 (already settled by a concurrent receive); ignoring.")]
    private static partial void LogSettleForHandoffReturned400(ILogger logger, string eventId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ensured event type {EventTypeId} is defined.")]
    private static partial void LogEnsuredEventTypeIsDefined(ILogger logger, string eventTypeId);
}

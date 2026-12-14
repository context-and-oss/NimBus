# Logging Improvements Plan (6 PRs)

Focused series of six pull requests addressing the findings from the 2026-12-14 logging audit across `src/`. Each PR branches independently from `master`, stays scoped to one concern, preserves backward compatibility for published packages, and ships with regression tests.

## PR 1 — `fix/logging-correlation-and-bugs`
- Add `MessageLogScope` and non-throwing identity helpers in `NimBus.Core` (`NimBus.EventId`, `NimBus.MessageId`, `NimBus.SessionId`, `NimBus.CorrelationId`, `NimBus.EventTypeId`, `NimBus.From`, `NimBus.To`, `NimBus.MessageType`, `NimBus.IsDeferred`; deliberately excluding `EventJson` to avoid PII leaks).
- Open `BeginMessageScope` in `MessageHandler.Handle` and `ResolverService.Handle` so all framework, middleware, and user `IEventHandler<T>` logs carry message correlation properties.
- Emit `NimBus.EventId` alongside `EventId` in `AuditLogService`, match both `NimBus.EventId` and `EventId` in `ApplicationInsightsService.GetLogs`, and null-guard `To`/`From` in `EventImplementation.GetEventDetailsLogsIdAsync`.
- Replace direct `messageContext.EventId` reads in `MessageHandler` catch blocks with `GetEventIdOrDefault()` so malformed messages never throw during logging before dead-lettering; fix the copy-paste log call when `NotifyDeadLettered` fails after a successful dead-letter.
- Fix `src/NimBus.WebApp/appsettings.json` (`Default: Information` and move `Microsoft.Hosting.Lifetime` inside `Logging:LogLevel`).
- Update `docs/pipeline-middleware.md` to reflect built-in message scope enrichment.

## PR 2 — `fix/logging-exception-context-and-silent-catches`
- Pass `Exception` (not `ex.Message` or `null`) to `[LoggerMessage]` across `ClassificationRetentionWorker`, `MessageHandler.LogPermanentFailure`, `EventRowEnrichment`, `EventImplementation.Queries`, `EventImplementation.OperatorActions`, `HandoffSettlementService`, and `AlertRuleEvaluator`; log safe `ExceptionType` in `InboxDuplicateDetector.CreateStoreException`.
- Add logging to broad `catch (Exception)` blocks returning 503 or silently failing in `IntegrationIntelligenceControllers`, `IntelligenceSettingsController`, `NotificationLifecycleObserver`, `RequestJsonHandler`, `EndpointCircuitBreaker`, and `EndpointImplementation.SetSubscriptionStatusMetadata`.

## PR 3 — `refactor/logging-levels-and-templates`
- Replace dynamic `{Prefix}` log templates in `StrictMessageHandler` with distinct `[LoggerMessage]` methods and downgrade routine per-message start/completion logs to `Debug`.
- Align log levels: `LocalDevAuthHandler` (`Error` → `Critical`), `MessageHandler.LogTransientError` (`Error` → `Warning`), `EventImplementation.OperatorActions` 400 validation errors (`Error` → `Warning`), and `ResolverService` storage-unavailable / abandon-for-retry (`Information` → `Warning`).

## PR 4 — `feat/logging-security-and-privacy`
- Add OWASP A09 security logging to `AccountController` (failed logins, lockouts, sign-ins, logouts, registrations, password resets) without logging secrets or raw emails.
- Mask recipient email PII in `SmtpEmailSender`.
- Replace runtime `Console.Write*` bypasses in `Startup.Security.cs`, emit structured startup warning when `IntelligenceSettingsSnapshot.LoadFailed` is true, and add `ILogger` support to `ServiceBusTopologyProvisioner` and `AsyncApiExporter` while preserving backward-compatible overloads.

## PR 5 — `feat/logging-infrastructure-observability`
- Add optional `ILogger` + `[LoggerMessage]` diagnostics to `SqlServerOutbox`, `SqlServerInbox`, and `AzureTableInbox` (schema lock waits, migrations, purges, requeues) with backward-compatible constructors.
- Add operational logs to `DeferredMessageProcessor`, `SqlServerMessageTrackingStore`, `AlertWebhookSender`, `SmtpAlertMailSender`, and `AzureAccessTokenCache`.

## PR 6 — `chore/logging-source-gen-and-eventids`
- Convert remaining 13 `_logger.Log*` calls (`AzureCostClient`, `AzureCostSnapshotService`, `AccountController`) and 7 `LoggerMessage.Define` delegates (`ClassificationRetentionWorker`, `FailureClassificationReader`, `IntegrationIntelligenceRegistration`, `DeferredMessageProcessor`, `BrokerLinkProcessor`) to `[LoggerMessage]`.
- Remove `CA1848` and `CA1873` from `WarningsNotAsErrors` in `Directory.Build.props`.
- Standardize structured log property names (`Endpoint` → `EndpointId`, `TopicName` → `Topic`, `SubscriptionName` → `Subscription` where non-breaking) and add explicit `EventId`s on core operational logs.

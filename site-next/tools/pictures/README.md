# NimBus WebApp Pictures Generator

Captures the 36 WebP pictures (9 views × dark/light × desktop/mobile) and `images.json` under
`site-next/images/webapp/` directly from the real `v5.15.1` `NimBus.WebApp` server running on
Kestrel (`127.0.0.1`), backed by `InMemoryMessageStore` and `CrmErpDemo.Contracts`.

## How it works

1. `host/PictureHost.csproj` (kept outside `src/NimBus.slnx`) references the `v5.15.1` checkout
   passed via `-p:NimBusSource=<path>` with `SkipSpaBuild=true`.
2. `Program.cs` starts `NimBus.WebApp.Startup` on an ephemeral `127.0.0.1` port, serving the
   already-built `ClientApp/build/public` SPA, SignalR `/hubs/gridevents`, and all `/api/v1/*`
   controllers.
3. `DemoSeeder.cs` feeds a 24-hour delivery timeline (~3,000 deliveries across all eight
   `CrmErpDemo.Contracts` endpoints, including four unresolved failures and two deferred session
   updates) through the real `ResolverService` and `ResponseService`. All metrics, histograms,
   latency aggregates, error groups, blocked session counts, histories, and `[Sensitive]` PII masks
   (`TaxId` -> `******5678` + `$piiMasked: true`) are computed by the server itself.
4. `capture.mjs` drives `website/`'s Playwright (`browser.mjs`), blocks service workers and any
   HTTP/WebSocket request leaving `127.0.0.1:<port>`, captures the eight incident views, triggers
   recovery through the real WebApp API (`POST /api/v1/event/audit/{id}` and
   `POST /api/v1/event/resubmit/{id}/{msgId}`), captures the recovered Audit view, checks failed
   totals across every rendered variant, and publishes the WebP files and `images.json`.

## What is replaced

- `INimBusMessageStore` (+ `IStorageProviderRegistration` / `IStorageProviderCapabilities`) ->
  `InMemoryMessageStore` (all 16 narrow store interfaces registered by `Startup` delegate to it).
- `LocalDevAuthHandler` -> `PictureUserAuthHandler` (signs in as `Alex Wilber`,
  `alex.wilber@example.com`, Site Owner without `PII Reader`).
- `IManagerClient` -> `ForwardingManagerClient`, which forwards real WebApp API resubmissions into
  `ResolverService` (emitting `ResubmissionRequest`, `ResolutionResponse`, and replaying the two
  deferred session updates) so recovery goes through `OperatorCommandCoordinator` and
  `ResolverService`.
- `IServiceBusManagement`, `IHeartbeatMessageSender`, `IResolverDeadLetterClient`,
  `IApplicationInsightsService`, `IIntelligenceSettingsStore` -> no-op stubs so nothing contacts
  Azure, SQL Server, or Application Insights; NimBus `IHostedService` background workers are
  removed.

## What is written by hand

- **Moves the clock, changes nothing else**: `InMemoryMessageStore.Upsert` stamps
  `UnresolvedEvent.UpdatedAt = DateTime.UtcNow`. Right after each `ResolverService.Handle` write,
  `DemoSeeder.StampUpdatedAtAsync` sets `UpdatedAt` on the stored row to that message's timeline
  timestamp, and `SettableTimeProvider` supplies `TimeProvider` to the host.
- `TimedMessageContext` (subclasses `InMemoryMessageContext` to carry historical `EnqueuedTimeUtc`
  and `NimBusSource`) and `ResolverForwardingSender` (`ISender` stamping `From` and `MessageId` as
  Service Bus forward rules do).
- Non-Resolver operational records written via the store interfaces: site/endpoint ACLs, endpoint
  metadata and heartbeats, Resolver service health, one firing alert rule on `ErpEndpoint`, and
  one active acknowledgement on `OrderProcessEndpoint`.

## Running

```powershell
# 1. Build the host once (keep bin/obj outside the tag checkout):
dotnet build site-next/tools/pictures/host/PictureHost.csproj `
  -m:1 -p:NimBusSource=C:/Git/NimBus-v5151 -p:SkipSpaBuild=true -p:Version=5.15.1 `
  --artifacts-path "$env:TEMP/nimbus-picture-host"

# 2. Capture all 36 WebP files and images.json:
node site-next/tools/pictures/capture.mjs `
  --host-dll "$env:TEMP/nimbus-picture-host/bin/PictureHost/debug/PictureHost.dll" `
  --nimbus-source C:/Git/NimBus-v5151
```

# CrmErpDemo: server-side traffic generator with usage patterns (CRM and ERP)

## Context

The demo's only traffic source is crm-web's browser simulator (`Crm.Web/src/simulator.ts`): constant rate, fixed action mix, CRM only, and it stops when the tab closes. ERP has nothing. To show realistic load in the Azure demo (and in the new Application Insights wiring from PR #520) you want traffic from **both** CRM and ERP that keeps running without a browser, with **different usage patterns** set independently per side.

Decisions (from you): run it **server-side in crm-api and erp-api**, controlled from both web apps; patterns **Business day, Bursts, Batch import**. It replaces the browser simulator.

## Approach

Each API gets a background `TrafficGenerator` that plays the role of users: it calls the API's **own HTTP endpoints over loopback**, so simulated actions take exactly the path a user's do (validation, outbox on ERP, `IPublisherClient`, audit interceptor) and appear as requests in App Insights. No endpoint is refactored.

### 1. Shared, pure pattern logic — `CrmErpDemo.Contracts/Demo/Traffic/` (next to the existing `Demo/ErpFailureReasons.cs`)

- `TrafficPattern` enum: `BusinessDay`, `Bursts`, `BatchImport`.
- `TrafficSettings` record with defaults: `PeakPerMinute` (10–300, default 60), `CycleMinutes` (Business day: one compressed "day", default 10), `BurstEveryMinutes` (5), `BurstSeconds` (30), `BackgroundShare` (Bursts' quiet rate as a share of peak, 0.1), `BatchSize` (50), `BatchEveryMinutes` (10). Validation clamps every field.
- `TrafficCurve.RateAt(settings, elapsed)` → `(perMinute, phase)`, pure and unit-tested:
  - **Business day**: piecewise-linear working-day shape over the cycle: night 5% of peak, morning ramp to 100% by "10:00", lunch dip to 50%, afternoon 90%, evening ramp down. Phase names like "Night", "Morning ramp", "Lunch", "Afternoon peak".
  - **Bursts**: `BackgroundShare × peak` normally; full peak for `BurstSeconds` every `BurstEveryMinutes`. Phases "Background" / "Burst".
  - **Batch import**: zero between batches; a batch of `BatchSize` creates at the peak rate every `BatchEveryMinutes`. Phases "Importing 23/50" / "Waiting for next import".
- `TrafficCurve.Preview(settings, points: 48)`: the shape over one cycle for the panel's mini chart (computed server-side so the UI never duplicates the maths).
- `DemoFakeData`: C# port of the web apps' `fakeData.ts` (company, person, countries). CRM keeps its routing-key countries; ERP uses its own list.

### 2. Generator per API — same shape in `Crm.Api/Traffic/` and `Erp.Api/Traffic/`

- `TrafficState` singleton (in memory, like `PartnerLeadsState`): settings + running flag + stats (`actions`, `failures`, `currentPerMinute`, `phase`, `lastAction`, `startedAt`). Restart = stopped.
- `TrafficGenerator : BackgroundService`: a loop that reads `TrafficCurve.RateAt`, waits `60/rate` s with ±30% jitter (1 s re-check when the rate is 0), and runs at most 2 actions concurrently (as the browser simulator does). Batch import counts its batch.
- `CrmTrafficActions` / `ErpTrafficActions`: typed `HttpClient` against the app's own address, which comes from `IServerAddressesFeature` with wildcard hosts mapped to `localhost`. It sends `X-Demo-Service-Key` (`DemoSignIn.ServiceKeyHeader`, value from `Demo:ServiceKey`) when sign-in is on, as the adapters do. Action mix = the existing weights from `simulator.ts` (creates 50%, updates 35%, deletes 15%); Batch import = creates only.
  - CRM: accounts and contacts (keeps **Sloppy data entry**: about 20% of accounts with country `UK`).
  - ERP: customers and ERP contacts.
- Endpoints in each `AdminEndpoints.cs`: `GET /api/admin/traffic` (settings + stats + preview), `PUT /api/admin/traffic` (settings + `running`). Behind the same demo sign-in as the other admin routes.
- Registration in each `Program.cs`: `AddSingleton<TrafficState>()`, `AddHttpClient<…TrafficActions>()`, `AddHostedService<TrafficGenerator>()` (unique class per app, so the AddHostedService dedup trap doesn't apply).

### 3. UI — a "Traffic" panel in both web apps

- `Crm.Web/src/components/admin/traffic-panel.tsx` and `Erp.Web/src/components/admin/traffic-panel.tsx` (the two apps keep their own shell copies): Start/Stop switch, pattern select, peak-rate slider (10–300/min, the existing range), the pattern's own fields, Sloppy toggle (CRM only), a 48-point mini chart of the cycle with a "now" marker, and a live status line (phase, current rate/min, actions, failures) polled every 2 s. The panels follow the existing server-state panels such as `Erp.Web/src/components/admin/processing-delay-panel.tsx`, and their api calls go in each `api.ts`.
- crm-web: the panel replaces `SimulatorPanel`. The header "Simulate" indicator in `AppShell.tsx` reads the server state. Delete `simulator.ts` and `simulator-panel.tsx`.
- erp-web: the panel is added above the other admin panels in `AppShell.tsx`.

### 4. Docs

- `samples/CrmErpDemo/README.md`: replace the "Simulate" description with a "Simulated traffic" showcase: the three patterns, a CRM business day next to an ERP batch import, and where to watch it (nimbus-ops Monitor/Flow, App Insights requests).
- Copy this plan to `docs/plan/2026-12-02-crmerp-traffic-patterns.md`, which is unpublished like the other plans (check `website/docs-scope.js`).

### Branch / delivery

New worktree and branch `feat/crmerp-traffic-patterns` from `origin/master`. It is independent of PR #520: no stacking, one PR with one commit per part (pattern logic, generators, UI, docs). Conventional Commits: `feat(samples): …`.

## Verification

1. **RED → GREEN (MSTest, `tests/CrmErpDemo.AppHost.Tests`)**
   - `TrafficCurveTests`:
     - Business day: night ≈ 5%, peak = 100% at the morning peak, lunch dip.
     - Bursts: background vs burst windows and their boundaries.
     - Batch import: zero between batches, exactly `BatchSize` creates per batch.
     - Settings are clamped; the preview is 48 points.
   - `TrafficGeneratorTests` with a fake `HttpMessageHandler`, for CRM and ERP:
     - It calls the right routes, with the service-key header when configured.
     - Batch import issues only creates.
     - Sloppy sends `UK` to CRM about 20% of the time (seeded RNG).
     - Stop halts actions; failures are counted, not thrown.
   - Admin endpoint round-trip (GET/PUT `/api/admin/traffic`) through the alias-referenced APIs, as `PartnerLeadSwitchTests` does.
2. `dotnet build src/NimBus.slnx -c Release` and `dotnet test tests/CrmErpDemo.AppHost.Tests`.
3. `npm --prefix samples/CrmErpDemo/Crm.Web run build` and the same for Erp.Web (typecheck + build; neither app has unit tests).
4. **Live, locally:** `aspire run` the demo; start CRM Business day (2-minute cycle) and ERP Batch import (size 20, every 2 min).
   - Watch the phase and rate change in both panels.
   - Accounts, customers and contacts appear.
   - nimbus-ops shows CrmAccount*/ErpCustomer* traffic following the shapes.
   - Closing the browser does not stop it.
5. The e2e suite is untouched: no spec uses the simulator. I'll confirm with `grep` before pushing.

## Not in scope

- A Steady pattern (not selected; Bursts at 100% background share or a long business-day peak covers it).
- Persisting traffic settings across API restarts (in memory, like the other demo toggles).
- An AppHost setting to autostart traffic on deploy.

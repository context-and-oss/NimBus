# ADR-020: An In-Repo Service Bus Emulator Instead of the Microsoft Emulator

## Status
Accepted (2026-08). Shipped in v3.1.0 as `src/NimBus.ServiceBusEmulator` and
`src/NimBus.ServiceBusEmulator.AspireHosting`.

## Context

Local development needed either a real Azure Service Bus namespace or the official Microsoft
emulator container. The demo ran the Microsoft emulator behind a flag, and that exposed three
blocking problems:

1. **No usable admin plane.** The Microsoft emulator serves its HTTP admin endpoint on a separate
   port (5300). The SDK's connection-string URL synthesis never finds that port, and Aspire does not
   expose it (aspire#14041). As a result `ServiceBusTopologyProvisioner` could not run. The demo
   skipped the provisioner in emulator mode and pre-declared its topology in a static JSON file that
   had to match the provisioner exactly. Every WebApp screen backed by `IServiceBusManagement`
   (subscription listing, counts, pause and resume, purge) degraded locally.
2. **Warm-up flakiness.** The emulator dropped AMQP connections and threw
   `MessagingEntityNotFound` while warming up. The demo-video harness had to use a real namespace.
3. **Operational weight.** It needs two containers (the emulator plus SQL Server), and a topology
   change means a restart. It caps entities at 100 MB, allows 50 entities, caps TTL at 1 hour, and
   keeps nothing across restarts.

Since `Azure.Messaging.ServiceBus` 7.20.1, both SDK clients follow one connection string with
`UseDevelopmentEmulator=true`. `ServiceBusClient` speaks plain AMQP over TCP and honours a custom
port. `ServiceBusAdministrationClient` speaks plain HTTP on the same host and port. Both derive the
host *and* the port from the same `Endpoint=` value.

## Decision

NimBus ships its own emulator: a .NET process built on AMQP.Net Lite and Kestrel. It implements
exactly the Service Bus surface NimBus uses and runs as an ordinary Aspire project resource or as a
tool package.

- **One port for both planes.** A TCP multiplexer classifies each connection by its first bytes: the
  8-byte AMQP header goes to the AMQP front end, an HTTP method token goes to Kestrel. A single
  connection string therefore serves the data plane and the admin plane. This is the decision the
  rest of the design rests on.
- **The unmodified SDK and unmodified NimBus code.** The provisioner runs as it does against Azure,
  so there is no second topology definition. The WebApp admin screens work locally.
- **Readiness, not liveness.** `GET /health` returns 200 only once both front ends and the broker
  core are ready, so `WaitFor` removes the warm-up race.
- **Loopback only, fail closed.** Authentication is accept-all, so the process refuses to bind
  anything but loopback, with no override.

## Intentional divergences from Azure

- Service Bus message deferral (receive-by-sequence-number, the defer disposition) is rejected
  loudly. NimBus defers through its own `Deferred` subscription, and the SDK defer API is not used.
- SAS signatures and Entra tokens are accepted but not validated.
- Queues, general transactions (except the single dead-letter replay shape the Resolver uses),
  transfer dead-letter browsing, WebSockets, partitioning and duplicate-detection enforcement are
  not implemented.
- There are no Azure quotas, only safety bounds: a memory budget, a per-message size limit and
  connection and link caps.
- Messages, locks and session state live in memory. Only the topology is journaled.

## Alternatives considered

1. **Keep the Microsoft emulator and hand-build a second admin connection string.** Rejected: it
   keeps the static topology file as a second source of truth, the warm-up flakiness and two
   containers.
2. **Use `Microsoft.Azure.Amqp` as the broker library.** Rejected: its listener side is internal.
3. **Vendor an existing community emulator.** Rejected: its scope is broader than NimBus needs and it
   would need its own licence and audit review. Its design (a multiplexer, AMQP.Net Lite and
   delivery-tag rewriting) did confirm that the approach is feasible.

## Consequences

- The emulator is the default for `src/NimBus.AppHost` and the demo AppHost. A real namespace is
  opt-in.
- Fidelity is backed by the `CommonFidelity` tests, which run against the emulator and, in
  `.github/workflows/servicebus-emulator-compat.yml`, against a real namespace. An SDK upgrade must
  pass both before the emulator can claim to support it.
- Any Service Bus feature that NimBus starts to use must be added to the emulator too, or local runs
  diverge from Azure.

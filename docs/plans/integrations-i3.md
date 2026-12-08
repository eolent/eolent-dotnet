# Plan: secret settings, outgoing calls and webhooks (I3)

Status: proposed 2026-12-08. Step I3 of the integrations plan: the .NET implementation of the hub's secret settings (ADR 0020, `spec/settings.md`), the convention for outgoing HTTP calls, the webhooks module and the incoming-webhook helper (ADR 0021, `spec/events.md` sections 9 and 10). Background jobs (I2, `docs/plans/background-jobs.md`) are built; the re-encryption job and the webhook retries run on them. The Kotlin stack is the next step (I4).

## Why

Integrations need three things that do not exist here yet. An operator must be able to give the application an API key or a partner's shared secret at run time without the value ending up readable in the database, a log or an API answer. Module code that calls an outside service needs one way to do it with timeouts, safe retries and telemetry, instead of each module writing its own `HttpClient` code. And events must leave the application as signed webhooks, while calls from outside services must be verified, bound to a tenant and de-duplicated before a handler runs. The hub specifies all three and has conformance tests for them (categories `secretSettings`, `webhooks`, `incomingWebhooks`).

## What exists, what is missing

| Need | State |
|---|---|
| Settings | `ISettings` and `ISettingStore` in the kernel (D9b); the only store is `InMemorySettingStore`. There is **no settings module**: no database store, none of the eight operations of `spec/settings.md` section 3 |
| Secret settings | none: no `valueType` `secret` in the schema copy or the checks, no encryption, no write-only rule, no audit rule |
| Data Protection key ring | `AddEolentListQueries` calls `AddDataProtection()` with the defaults; **the deployment kit does not persist or back up the key ring**: the container keeps the keys in its own file system, so every new container starts with new keys (today that only invalidates list cursors). This is the "to verify" item of the integrations plan, and the answer is negative: the kit is fixed in the first step below, before any secret is stored |
| Outgoing HTTP | the template exports HTTP client spans when OpenTelemetry is configured; no convention, no resilience, no address check |
| Outbox | at-least-once delivery to in-process `IEventSubscriber`s, one message at a time, every subscriber of a type in turn; a subscriber names exact types. A slow subscriber holds up the whole outbox, so webhook requests must not be made inside a subscriber (12.1 of the integrations plan: the webhook sink gets **its own delivery table and dispatcher**; the subscriber only writes delivery rows) |
| Idempotency store | `eolent_idempotency`, unique on tenant, subject and key, rows kept 24 hours, the claim saved with the unit of work |

## Libraries (ADR 0005)

| Library | Version | Licence | Use |
|---|---|---|---|
| Microsoft.Extensions.Http.Resilience | 10.11.1 (11.x targets the next runtime) | MIT (NuGet licence expression; dotnet/extensions) | The standard resilience pipeline of typed clients: timeouts, retries, circuit breaker |
| Polly.Core, Polly.Extensions, Polly.RateLimiting | 8.4.2, through the package above | BSD-3-Clause (NuGet licence expression) | Transitive; no Polly type in a public Eolent contract |
| StandardWebhooks | 1.1.2 | MIT (licence file in the package, which the scanner cannot read, so `license-overrides.json` gets an entry; no dependencies) | **Tests only**: the test receiver verifies Eolent's signatures with an existing Standard Webhooks library, as the "done" criterion asks |
| WireMock.Net | 2.36.0 | Apache-2.0 itself, but `WireMock.Net.Minimal` brings XPath2 (MS-PL, outside the allow-list) and SimMetrics.Net (licence the scanner cannot determine) | **Rejected** (checked 2026-12-08 with the licence tool on a scratch project). The test pattern for outgoing calls is a stub `HttpMessageHandler` with recorded responses, which needs no package |

A hub pull request (eolent/eolent#116) adds the rows to the ADR 0005 table before the code that uses them is merged, as for Cronos and PublicHoliday. ASP.NET Core Data Protection is part of the shared framework and needs no row.

## Design

### 1. The key ring and secret values (kernel)

- **`AddEolentDataProtection(configuration)`** (`Eolent.Kernel.AspNetCore`, called by the template host; `AddEolentListQueries` keeps working without it): application name `Eolent:DataProtection:ApplicationName` (so several instances share keys), keys persisted to the folder `Eolent:DataProtection:KeysPath`, and, when `Eolent:DataProtection:CertificatePath` is set, the keys protected with that certificate. In Production a host that declares any secret setting, or installs the webhooks module, **refuses to start** when no key folder is configured: keys that die with the container would make every stored secret unreadable after the next deployment.
- **Deployment kit**: `compose.yaml` gets a named volume `keys` mounted at the configured folder for `host` and `migrate`. `backup.sh` copies the key ring at each backup, but **not into the folder of the dumps**: into a folder of its own (`deploy/key-backups` by default, `--keys-to` to change it, git-ignored), as `app-<same stamp>.keys.tar` with a checksum, so that the encrypted secrets and their keys are never in one folder; `restore.sh` and `restore-drill.sh` find the copy by the dump's stamp (`--keys-from`). `DEPLOYMENT.md` says the key ring is as important as the database and is kept apart from it on purpose (the specification asks for it to be stored apart from the encrypted values): the two folders are copied off the machine to **different places with different access**, and a deployment that wants the key copies to be harmless on their own sets `Eolent:DataProtection:CertificatePath`, so the key files are encrypted with a certificate that is kept in a third place. The CI job of the kit (`compose file of a generated application`, `backup and restore`) proves a secret written before the backup is still readable after the restore.
- **`ISecretProtector`** (kernel): `Protect(purpose, value)`, `Unprotect(purpose, protectedValue)` and `NeedsReencryption(purpose, protectedValue)`, over `IPersistedDataProtector` with the purpose `Eolent.Secrets.v1/<purpose>`; a setting's purpose is its name, a webhook secret's is `Webhooks.Subscription`. No method puts a value in an exception message.

### 2. Secret settings (kernel)

- **Manifest**: the schema copy gets the hub's `secret` value type with its rules (`scope` `global` or `tenant`, no `default`); `ManifestChecks` repeats them with clear messages, as it does for jobs.
- **`ISettings`**: a secret is read with `GetAsync<string>` like any string (decrypted, in the tenant context of the call); `SetAsync` encrypts before the store sees it and refuses an empty string (`400 Eolent.Validation`); a new `GetStateAsync(name, level, context)` returns `IsSet` and `UpdatedAt` without decrypting. The cache keeps the encrypted form, never the plain value.
- **`ISettingStore`** gains the time of the last change (`GetEntryAsync` returns value and `UpdatedAt`); `InMemorySettingStore` follows. A store implementation never sees a plain secret.
- **Audit**: a change of a secret setting is recorded with `redacted` `true` and no `old` or `new`, whatever the setting's name (ADR 0020 decision 4).
- **Logs**: a test writes a secret through every path (set, read, cache, a failing store, an invalid value) with a capturing logger and fails if the value appears in any line or exception.

### 3. The settings module (`Eolent.Settings`)

- Five layers like the other platform modules; the manifest is the hub's `spec/examples/settings.module.json` (permissions `Settings.Settings.*` and host `Settings.HostSettings.*`, entities `SettingValue` and `HostSettingValue`, the eight operations of `spec/settings.md` section 3).
- **Store**: tables `eolent_setting_values` (tenant-scoped: tenant and user levels) and `eolent_host_setting_values` (global level), each with the name, the JSON value (the protected text for a secret), `UpdatedAt` and a version. `EfSettingStore` replaces the in-memory store when the module is installed; the cache rules of D9b stay.
- **Operations**: list and get return `name`, `valueType`, `scope` and `value`/`isSet`, or `isSet`/`updatedAt` for a secret; `PUT` with `{ "value": ... }` answers `200` with the representation, `DELETE` answers `204` and is not an error when nothing is set; an undeclared name, or a `global` setting on the tenant operations, is `404 Eolent.NotFound`. In a single deployment the host operations are hidden by the existing rule for host-only operations.
- **Audit**: set and clear are `update` entries of the setting's row with one change at `/value` (redacted for a secret). The specification names the resource type `Settings.Setting` while its example manifest declares the entity `SettingValue`; the kernel names resource types `<Module>.<Entity>`, so the entries say `Settings.SettingValue`. The conformance suite does not check the type; eolent/eolent#117 changes the specification to the entity names, as `spec/audit.md` defines a resource type.
- **Re-encryption**: the host job `Settings.Secrets.Reencrypt` (daily, on the I2 scheduler) rewrites every secret value and every webhook secret whose key is no longer the current one, in batches, each a conditional update on the row's version; the log says how many it rewrote and how many still use an old key. Data Protection never deletes old keys itself, so the job is what makes removing an old key safe; `DEPLOYMENT.md` says when that is.
- **Data contracts** on PostgreSQL and SQL Server: levels, isolation between tenants, `UpdatedAt`, the protected column never holds the plain value, re-encryption.

### 4. Outgoing HTTP calls (`Eolent.Kernel.Http`, a new package)

A separate package, so a module that calls nothing does not bring Polly into its application.

- **`services.AddEolentHttpClient<TClient, TImplementation>(name, o => ...)`**: a typed client from `IHttpClientFactory` with the standard resilience pipeline: 10 seconds per attempt and 30 in total by default, a circuit breaker per client, retries with jittered backoff **only** for `GET`, `HEAD`, `OPTIONS` or a request marked with `request.SetRetryable()` (a call that carries the outside service's idempotency key). The base address comes from a setting the client names (`o.BaseAddressSetting = "Rates.Cnb.BaseAddress"`), so a test or a staging deployment changes it without code.
- **Telemetry and logs**: one structured log line per call (client, method, the path template if given or the path without the query, status, duration, attempt) and the span of the HTTP client instrumentation under the current trace (a job run's trace when a job calls). No bodies and no headers are logged; the default HTTP client logging of the factory, which writes headers, is replaced for Eolent clients.
- **Safe addresses**: `o.CheckAddresses = true` for a client whose target a tenant or an operator can set. The client then uses a `SocketsHttpHandler` whose `ConnectCallback` resolves the host, refuses a private, loopback, link-local or unspecified address (IPv4, IPv6 and IPv4-mapped IPv6), connects to the address that passed and keeps the host name for `Host` and TLS, and never follows redirects (ADR 0021 decision 5). `https` is required outside Development. A test deployment may exempt named host and port pairs (`Eolent:OutgoingAddresses:Exempt`); a Production host refuses to start with an exemption.
- **`docs/integrations.md`**: the convention (a typed client per outside service, timeouts, which calls may be retried, the circuit breaker, telemetry, secrets from secret settings, addresses from settings), the test pattern (one test per failure the caller must survive: timeout, `5xx`, a malformed body, an empty answer) and the incoming-webhook convention of section 6.

### 5. The webhooks module (`Eolent.Webhooks`)

- Five layers; the manifest is the hub's `spec/examples/webhooks.module.json` (14 operations, tenant and host permissions, the two `paused` events).
- **Subscriptions**: `WebhookSubscription` (tenant-scoped) and `HostWebhookSubscription` (`tenancy` none) with `url`, `eventTypes` (exact types or `prefix.*`), `active`, `secretSetAt`, the protected current secret and, during an overlap, the protected previous one with its end. The secret is 32 random bytes, `whsec_<base64>`, returned only by create and rotate. Create checks the address (section 4) and answers `400 Eolent.Validation` for a private one; `PATCH` (merge patch with `If-Match`) changes `url`, `eventTypes` and `active`, and re-checks a new `url`. An unknown action on a subscription or a delivery is `404`, like any path that is not mapped.
- **From the outbox to deliveries**: one `IEventSubscriber` for every event type (the kernel gets a subscriber that names `*`, the one change to the outbox) that, inside the delivery scope of the event's tenant, inserts a delivery row for each active matching subscription: tenant subscriptions for events with that `tenantid`, host subscriptions only for events without one. The row is unique on subscription and event id, so a redelivery of the outbox message adds nothing. It holds the event JSON exactly as published.
- **Delivery dispatcher**: a background service with its own table, so the outbox never waits for a receiver. Each round claims due deliveries with a conditional update (status and attempt, as the jobs store does), at most one in flight per subscription and a bounded number overall, so a slow receiver holds up only its own subscription. A request is a `POST` with `Content-Type: application/cloudevents+json`, the stored event as the body, `webhook-id` = event id, `webhook-timestamp`, and `webhook-signature` with `v1,<base64>` for the current secret and, during an overlap, the previous one. A `2xx` within 15 seconds is a success; anything else is retried with exponential backoff (doubling from 30 seconds, capped at one hour) **until 3 days after the delivery's first attempt** (`DeliveryRetryPeriod`, at least the 24 hours the specification asks for); then the delivery is marked `failed` and is retried only by a resend. A subscription whose attempts have all failed for the same 3 days (`PausePeriod`, from the first failure after its last success, creation or reactivation; a success resets it) is set inactive and `webhooks.subscription.paused` or `webhooks.host-subscription.paused` is published in the same transaction. With the two periods equal, a receiver that is down keeps getting attempts until its subscription is paused, so the pause rule never counts a window without attempts; a deployment that shortens the retry period below the pause period gets a check at start-up that refuses it.
- **Deliveries API**: list with `filter[subscriptionId]` and `filter[status]`, newest first, keyset paging; `actions/resend` queues the delivery again with the same `webhook-id` and answers `202`. Tenant and host deliveries are separate tables, read only through their own operations.
- **Retention**: delivered rows older than 30 days are removed by the host job `Webhooks.Deliveries.Prune`.
- **Tests**: a Kestrel receiver on loopback (exempted) that verifies every request with the `StandardWebhooks` library; the dispatcher with a slow and a failing receiver next to a healthy one; rotation with both signatures; the address check with names that resolve to `127.0.0.1`, `10.0.0.1`, `169.254.169.254`, `::1` and `::ffff:127.0.0.1`; data contracts for the delivery claim on PostgreSQL and SQL Server.

### 6. The incoming-webhook helper (`Eolent.Kernel.AspNetCore`)

- **`endpoints.MapEolentIncomingWebhook(pattern, handler, o => ...)`** maps a `POST` endpoint outside the user API's authentication (no `/api/v1` prefix, not in the OpenAPI description, `[EolentTenancy]` set by the helper) and runs, in the order of `spec/events.md` section 10:
  1. **Body limit** (256 KiB default): a declared length over the limit is `413` at once; otherwise the body is read into a buffer that stops at the limit (`413`).
  2. **Tenant**: `o.Tenant` is either a route value bound through an `IIncomingWebhookRegistrations` the module supplies (the segment maps to a tenant's registration with the sender; an unknown segment answers the same `401` as a bad signature), or the module's bound tenant. The body is never read for the tenant.
  3. **Verification** on the raw bytes: `o.StandardWebhooks()` or `o.Hmac(header, algorithm, signedContent)`; the secret is read from a secret setting (`o.SecretSetting = "Payments.Gateway.WebhookSecret"`) in the tenant of step 2; a timestamp outside 5 minutes is refused; any failure is `401` problem details and nothing else runs.
  4. **Claim**: the sender's event id (`webhook-id` for Standard Webhooks, or a configured header or JSON field, read after verification) is claimed in the idempotency store under the subject `incoming-webhook:<endpoint name>` in the tenant; a repeat returns the kept response, also with another body (logged); while the first is still running the repeat gets `409`. Incoming keys are kept 7 days (the store gets an expiry per claim; `Idempotency-Key` keeps its 24 hours).
  5. **Handler** with the event context actor `system` and `x-component` `incoming-webhook:<endpoint name>`; the handler saves through the unit of work, which carries the claim, and should answer quickly and leave long work to a job.
- **Tests**: every refusal path changes nothing (wrong signature, old timestamp, no signature, unknown segment, oversize body), the second notification with the same id has one effect, the decoy tenant in the body is ignored, and a handler failure releases the claim so the sender's retry runs again.

### 7. `eolent client add <module> <service>` and the MCP tool `add_client`

Writes the typed client (interface in Application, implementation in Infrastructure), its registration with `AddEolentHttpClient`, a manifest setting for the base address and, with `--auth key`, a secret setting for the API key with the header it is sent in, and a test with a recorded response through a stub handler (the pattern of section 4). `--json`, `--dry-run`, idempotent like `job add`. The tool is added to the hub's `spec/tooling/tools.v1.json` in a hub pull request first; `build/hub-ref.txt` moves to it.

### 8. Sample and conformance

Each step that builds a capability also adds it to the minimal sample and its fixtures, so the hub's suite proves it in the `conformance (sample)` job of the same pull request:

- settings module and `Widgets.Register.ApiKey` (a tenant secret) for `secretSettings`;
- webhooks module for `webhooks`: the CI job also starts the hub's `conformance/webhook-receiver`, sets `EOLENT_WEBHOOK_RECEIVER_URL` and exempts its address in the sample's configuration (Development only);
- an incoming endpoint `/hooks/conformance/{registration}` bound to tenant A's registration `alpha`, whose handler creates a widget named by `data.marker`, for `incomingWebhooks`, with the secret from `EOLENT_INCOMING_WEBHOOK_SECRET` written into tenant A's secret setting at start (the sample's seed data, not a production path).

`HUB_REF` moves to a hub commit that has the webhook categories (the I1 merge `799d78f` or later). The sample runs on PostgreSQL; SQL Server is covered by the data contracts of each step, as for jobs. The `eolent-saas` template installs the settings module (it replaces the in-memory store) and gets the key ring configuration; the webhooks module stays optional and is added by hand or by the skill.

## Pull requests

1. **This plan.**
2. **Hub**: the ADR 0005 rows (Microsoft.Extensions.Http.Resilience with Polly, StandardWebhooks for tests, WireMock.Net rejected): eolent/eolent#116.
3. **Key ring and secret values**: `AddEolentDataProtection`, the kit's volume, backup and restore of the key ring with its CI proof, `ISecretProtector`, the manifest's `secret` type, `ISettings` and `ISettingStore` changes, the audit rule, the log test.
4. **The settings module**: store, operations, audit, the re-encryption job, data contracts, the template wiring, and the sample's `secretSettings` capability.
5. **Outgoing HTTP**: `Eolent.Kernel.Http` (typed clients, resilience, logging, the address check) and `docs/integrations.md`.
6. **The incoming-webhook helper**: the helper, the per-claim expiry of the idempotency store, and the sample's `incomingWebhooks` capability.
7. **The webhooks module**: subscriptions, deliveries, dispatcher, rotation, pause, the `*` subscriber of the outbox, the Standard Webhooks test receiver, data contracts, and the sample's `webhooks` capability with the receiver in CI.
8. **`eolent client add`** and the MCP tool `add_client`, after the hub's tools contract pull request.

## Not in this plan

- References to an outside secret store (ADR 0020 decision 5, later).
- A call log table for outgoing calls (decided against: traces and logs only).
- A message broker module.
- The settings and webhooks screens (I5, eolent-react) and the `add-integration` skill (I8).
- Values per user through the API (`spec/settings.md` leaves them for later; `ISettings` already reads them).

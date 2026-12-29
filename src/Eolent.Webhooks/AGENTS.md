# AGENTS.md: the webhooks module

The webhooks module delivers events to HTTP receivers outside the application (spec/events.md section 9 of the hub, ADR 0021). The plan is `docs/plans/integrations-i3.md`; the convention for outside calls is `docs/integrations.md`.

## What it owns

- `WebhookSubscription` (tenant-scoped, `eolent_webhook_subscriptions`) and `HostWebhookSubscription` (`eolent_host_webhook_subscriptions`): `url`, `eventTypes` (exact types or a prefix ending in `.*`), `active`, the signing secret and during a rotation the previous one with its end. Both are secrets of the record (`WebhookSecrets`, four columns, `docs/secrets.md`): protected under the purpose of the row and the property. `SecretPurposes.WebhookSubscription` is only read, as a legacy purpose, until the re-encryption jobs of the settings module have rewritten the rows; the host warns at start-up while any row is on it, and the fallback is removed in a later release, only once the count is zero.
- `eolent_webhook_deliveries` (internal `WebhookDeliveryRow`: tenant and host deliveries under a tenant key, the nil UUID for the host, because the dispatcher reads across tenants; the API reads only by the current key) and `eolent_webhook_health` (since when all attempts of a subscription have failed).
- `WebhookFanOut`, the outbox subscriber of every event type (`OutboxSubscriptions.AllTypes`): in the delivery scope of the event's tenant it writes one delivery per active matching subscription (tenant subscriptions for events with `tenantid`, host subscriptions only for events without one), unique on subscription and event.
- `WebhookDispatcher` (run by `WebhookDispatcherService`): claims due deliveries with conditional updates (two instances never send the same attempt at once), at most one in flight per subscription and `MaxConcurrentDeliveries` in all, so a slow receiver holds up only its own subscription; a `POST` with `Content-Type: application/cloudevents+json`, the event exactly as published, `webhook-id` = event id, `webhook-timestamp`, `webhook-signature` (`v1,` HMAC-SHA256 of each valid secret, the current one first); `2xx` within `RequestTimeout` (15 s) is a success; otherwise retried with a doubling wait (30 s to 1 h) until `DeliveryRetryPeriod` (3 days) after the first attempt, then `failed`; a subscription whose attempts all failed for `PausePeriod` (3 days) is set inactive and `webhooks.subscription.paused` or `webhooks.host-subscription.paused` is published.
- A resend queues the delivery again with the same `webhook-id` and a new retry period. A claim sets `FirstAttemptAt`, so a resend that clears it during an attempt is seen by the same update that ends the attempt, which then leaves the delivery `pending` and due instead of its own outcome. Keep both writes single statements.
- The end of an attempt is conditional on the hold its claim wrote (`HeldUntil`), so a stalled instance whose attempt was taken over changes nothing; health and the pause are recorded only when that end changed the row.
- The host job `Webhooks.Deliveries.Prune` removes finished deliveries after `DeliveryRetention` (30 days).

## Rules

- **The secret is shown once**: in the answer of create and of `actions/rotate-secret`; reads show `secretSetAt` only. It is generated here (32 random bytes, `whsec_<base64>`), never chosen by a person.
- **Addresses are checked twice**: `OutgoingAddressGuard.CheckAsync` when a subscription is created or its URL changed (`400 Eolent.Validation`, `/url`), and at each connection (the delivery client has `CheckAddresses`); redirects are not followed; `https` outside Development. The conformance receiver is exempted only by `Eolent:OutgoingAddresses:Exempt` in a test deployment.
- **Receivers verify with a Standard Webhooks library.** The StandardWebhooks package for .NET checks only the first signature of the header, and the current secret's comes first, so a receiver that has the new secret verifies with it during a rotation; one still on the previous secret needs a verifier that checks each signature.
- **A host subscription has no way back from a pause in this version.** The hub's example manifest gives host subscriptions list, create, delete and rotate only (no get, no PATCH), so a host subscription that was paused after its deliveries failed is replaced: delete it and create a new one (it gets a new secret). A tenant subscription is reactivated with `PATCH` `{"active": true}`, which starts its failure period again. Adding host get and PATCH is a change of the hub's manifest first.
- An unknown action or any path that is not mapped is `404` (the hub's stub answered 200 for an unknown subscription action; that is not copied).

## Wiring

`builder.AddModule(new WebhooksModule(options?))`, `AddEolentData`, `AddEolentOutbox()`, `AddEolentDataProtection(configuration)`, `AddEolentOutgoingAddresses(configuration)`, `AddEolentListQueries()`, `AddEolentAudit()`; map with `endpoints.MapEolentWebhooks()`. The application's migrations create the four tables (`WebhooksModel`).

## Tests

`tests/Eolent.Webhooks.Tests` (the operations through the pipeline, the fan-out, the address checks, the signature verified by the StandardWebhooks library, matching, the manifest) and `tests/Shared/WebhooksContract` on PostgreSQL and SQL Server with a real receiver on loopback (a verified signature, one send across two dispatchers, retries to `failed` and the pause with its event, a resend with the same `webhook-id`, a slow receiver that does not block another subscription).

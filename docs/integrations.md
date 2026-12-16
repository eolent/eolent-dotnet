# Integrations: calling outside services, secrets and webhooks

How a module of an Eolent application talks to the outside world: calls to outside services (a register, a bank, a rates feed), the credentials they need, and webhooks in both directions. The decisions behind it are the hub's ADR 0020 (secret settings) and ADR 0021 (webhooks in and out); the plan of this implementation is `docs/plans/integrations-i3.md`.

## 1. A typed client per outside service

Each outside service gets one interface in the module's Application layer and one implementation in its Infrastructure layer, registered in the module's `ConfigureServices` with the package `Eolent.Kernel.Http`:

```csharp
services.AddEolentHttpClient<IRatesClient, CnbRatesClient>("Rates.Cnb", o =>
{
    o.BaseAddressSetting = "Rates.Cnb.BaseAddress";   // a string setting the module declares; tests and staging change it, not the code
});
```

The client then has:

- **Timeouts, always.** 10 seconds per attempt and 30 seconds for the whole call with its retries (`AttemptTimeout`, `TotalTimeout`). The `HttpClient`'s own 100-second timeout is turned off, so the pipeline decides.
- **Retries only when they are safe.** A transient failure (a timeout, a connection error, `408`, `429`, `5xx`) of a `GET`, `HEAD` or `OPTIONS` is tried again twice, with jittered exponential waits (`MaxRetries`, `RetryDelay`). A `POST`, `PUT`, `PATCH` or `DELETE` is **never repeated**, because a repeat could create something twice, unless the request carries the service's own idempotency key and is marked so: `request.SetRetryable()`.
- **A circuit breaker** per client: when half the calls of the last minute failed (with at least 10 calls), the circuit opens for 30 seconds and calls fail at once with `BrokenCircuitException`, so a service that is down does not hold every job run for its full timeout. A job that meets it fails its attempt and is retried by the scheduler later.
- **One log line per attempt**: client, method, path **without the query**, status or failure, duration, attempt. No header and no body is ever logged; the factory's default loggers, which write headers, are removed. The span of each call comes from OpenTelemetry's HTTP client instrumentation (the template turns it on with `OTEL_EXPORTER_OTLP_ENDPOINT`), under the trace of the request or of the job run that made it. Calls are not stored in the database.
- **No redirects followed.** A redirect is returned to the caller as it is.

## 2. Credentials are secret settings

A secret that belongs to a record (one per source, one per environment) is not a setting: it is a protected column, see [secrets](secrets.md).

An API key, a password or a client secret of an outside service is a **secret setting**, never a constant, a configuration file of the repository or an environment variable of the application (ADR 0020; the deployment's own secrets, such as the database password, are the exception and stay in the environment):

```json
{ "name": "Rates.Cnb.ApiKey", "valueType": "secret", "scope": "tenant" }
```

**The kernel sends it, not the module's code** (hub plan `docs/plans/outgoing-client-auth.md`). The client's registration names how the service authenticates, and `Eolent.Kernel.Http` reads the settings for every request, in the tenant context of the call:

```csharp
services.AddEolentHttpClient<IOctoClient, OctoClient>("Booking.Octo", o =>
{
    o.BaseAddressSetting = "Booking.Octo.BaseAddress";
    o.Authentication = OutgoingAuthentication.Bearer("Booking.Octo.ApiKey");   // or ApiKeyHeader(setting, "X-Api-Key"), Basic(userSetting, passwordSetting)
    o.Headers["Octo-Env"] = "test";                                             // a fixed header every call gets (never a secret)
    o.HeaderSettings["Octo-Capabilities"] = "Booking.Octo.Capabilities";        // a header whose value is a setting, read per call
});
```

- `HeaderSettings` are treated as credentials whatever their declared type (a token may be declared as a plain string); a value every call needs that is not a credential belongs in `Headers`. The credential and every header setting go **only to the origin** (scheme, host and port) of the base address, and outside Development only over `https`; a request to another address gets no credential, and a warning says so once.
- **A tenant that sets the base address gets only its own credential there** (ADR 0022 decision 5): when the tenant (or a user) set the base address setting, every setting of `Authentication` (a plain one too, such as Basic's user) and every header setting must be set by that tenant too; the deployment's value is never sent to a tenant's address, and the call stops with `OutgoingCredentialMissingException` instead.
- A setting without a value **stops the call before it is sent** with `OutgoingCredentialMissingException`, which names the setting and never a value.
- A header the request already carries **wins**: the kernel adds nothing under that name and does not read its setting. A client written before this option, which adds its own header, keeps working; to move it, set the option and delete the line that adds the header.
- `eolent client add <Module> <Service> --auth key|bearer|basic` (tool `add_client`) declares the settings and writes the option; the generated client does not touch the credential.

An operator sets it through `PUT /api/v1/settings/Rates.Cnb.ApiKey` (or the host operation for a global one); the API never returns it. The value is encrypted with the Data Protection key ring of the deployment (`Eolent:DataProtection:KeysPath`), which the deployment kit keeps on a volume and backs up into a folder of its own.

## 3. Addresses a tenant or an operator can set

When the target of a call comes from data a tenant or an operator controls (a webhook URL, a callback address, a partner's endpoint), set `o.CheckAddresses = true`. Every connection then goes through the `OutgoingAddressGuard`: the host is resolved, and the call is refused (`OutgoingAddressRefusedException`) when any of its addresses is private, loopback, link-local, unspecified, shared or multicast (IPv4 and IPv6, IPv4-mapped IPv6 included), unless the operator listed its private network for that client (below). The connection is made to the address that passed, so a second, different DNS answer cannot reach an internal service. `https` is required outside Development. Such a client **never uses an HTTP proxy** (`HTTP_PROXY`, `HTTPS_PROXY`, the system's settings), because a proxy resolves the name itself: it needs a direct route to its targets, webhook receivers included. When a proxy is configured for a target, a warning names the client once. Clients without the check use the proxy as usual. Check an address when it is stored too, with `OutgoingAddressGuard.CheckAsync(uri)`, so a person sees the refusal as a `400` and not as a failing delivery later.

### A system on a private network

An outside system that the company runs itself (a source-code server, an ERP) often has a private address, which the check refuses. Do not turn the check off for it: that also drops the pinning, the `https` requirement and the refusal of the cloud metadata address. Instead the operator lists the networks that one client may reach (hub ADR 0025), by the name the client was registered under:

```json
{
  "Eolent": {
    "OutgoingAddresses": {
      "Clients": {
        "Git.Server": { "AllowedNetworks": [ "10.20.0.0/16", "fd00:1234::/48" ] }
      }
    }
  }
}
```

As environment variables the entries are `Eolent__OutgoingAddresses__Clients__Git.Server__AllowedNetworks__0`, `__1` and so on. The client needs `o.CheckAddresses = true`.

- A private address is allowed only when the **resolved** address is inside one of the client's networks. A name with several addresses is allowed only when every one of them is public or allowed, and a call that needs the list is made to the first address of the answer only: if that address cannot be reached, the call fails and no other one is tried (for example a private name that also has an IPv6 address on a network without IPv6, when the resolver gives that one first). Pinning and `https` outside Development stay.
- Loopback, link-local (the cloud metadata address `169.254.169.254` and `fe80::/10`), unspecified and multicast addresses are refused whatever the list says, and so are the cloud metadata addresses `169.254.169.254`, `fd00:ec2::254`, `100.100.100.200` and `192.0.0.192`, although a listed range may cover them; an IPv4-mapped IPv6 address is judged as its IPv4 address.
- The host does not start, and the message names the entry or the client, when an entry is not a CIDR range, overlaps the addresses above, is not wholly inside `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`, `100.64.0.0/10` or `fc00::/7`, when a name is not a registered client, when that client does not check addresses, or when the name is `Webhooks.Delivery`: subscriber addresses are tenant data and keep the strict check.
- Each client with a list is logged once at start-up, as a warning.
- The list comes from the deployment's configuration. `EolentHttpClientOptions.AllowedNetworks` sets one in code, for fixed values only; never fill either from a setting, an entity, a request or a subscription.
- **Never list a client whose targets a tenant sets.** The host refuses a list for `Webhooks.Delivery` by its name, but it cannot tell that about a client of your own.
- **A broad range is broad.** `10.0.0.0/8` lets the client reach the whole company network, services that trust the network included; a cloud can have other internal services in `100.64.0.0/10` and `fc00::/7` than the metadata addresses above. List the networks of the system and no more.

A module that stores an operator's target for such a client checks it with `OutgoingAddressGuard.ForClient("Git.Server").CheckAsync(uri)`; the guard without `ForClient` allows no private address.

A test deployment may exempt named targets (`Eolent:OutgoingAddresses:Exempt`, `host:port` items, with `services.AddEolentOutgoingAddresses(configuration)`); a Production host refuses to start with one.

## 4. Tests: one per failure the caller must survive

Outgoing calls are tested with a stub `HttpMessageHandler` that answers from a script, put in place of the real handler:

```csharp
services.AddEolentHttpClient<IRatesClient, CnbRatesClient>("Rates.Cnb", o => o.BaseAddress = new Uri("https://rates.example.com/"))
    .ConfigurePrimaryHttpMessageHandler(() => new ScriptedHandler(Recorded("cnb-2026-12-08.txt")));
```

Keep the recorded answers next to the tests (an answer of the real service, with any personal data or credential removed). Write one test for each thing the caller must survive: a normal answer, a timeout, a `5xx`, a malformed body, an empty answer (a holiday with no rates), and, for a job, a run that is repeated. `tests/Eolent.Kernel.Http.Tests` shows the pattern. WireMock.Net was considered and not adopted: its dependency tree brings a licence outside the allow-list (hub ADR 0005).

## 5. Webhooks

- **Out:** the webhooks module (`Eolent.Webhooks`) delivers events to subscribers' URLs as CloudEvents, signed with Standard Webhooks; a receiver verifies with any Standard Webhooks library using the secret shown when the subscription was created. During a rotation both signatures are sent, the new secret's first: some libraries (the .NET StandardWebhooks package among them) check only the first signature, so update a receiver's secret when you rotate. A subscription whose deliveries fail for 3 days is paused: a tenant reactivates it with `PATCH` (`active` true); a host subscription, which has no `PATCH` in this version, is deleted and created again (with a new secret). See `src/Eolent.Webhooks/AGENTS.md`.
- **In:** a call from an outside service is received by the module that owns its effect, on an endpoint mapped with the incoming-webhook helper of `Eolent.Kernel.AspNetCore`, which limits the body, sets the tenant from the endpoint, verifies the signature on the raw bytes with a secret setting, claims the sender's event id and runs the handler as the `system` actor. The handler answers quickly and leaves long work to a job.

## 6. A screen that needs an outside service (route B)

When a screen needs an address lookup, a register entry or a status from an outside service, the default is that the screen calls **an operation of your module** and the module calls the service from the server with a typed client (section 1): the module keeps the credential, checks the permission, validates the answer and audits what it stores. A screen calls the service from the browser itself only in the cases of hub ADR 0022 (no secret, an answer the server does not trust, nothing to audit, a service that accepts the application's origin), with `createServiceClient` of `@eolent/api-client`. The Eolent access token goes to the application's own API only; the module never forwards it to the service.

- **One operation per use, with its own permission.** `GET /api/v1/vat-checks/{number}`, not "call this address". The request names what to look up and never where to call or what to forward; an operation that passes on a URL, a header or a body of its caller is an open relay with the application's credentials, and the platform has none (ADR 0022 decision 6).
- **A screen waits only for a short call.** Give the client a total time of about 5 seconds, with an attempt time under it (`o.AttemptTimeout = TimeSpan.FromSeconds(2); o.TotalTimeout = TimeSpan.FromSeconds(5);`, the total may not be shorter than one attempt), so the form answers instead of hanging for the 30 seconds of section 1. Work that takes longer is a background job: the operation starts it and answers `202`, and the screen reads the run, see the hub's `spec/jobs.md`.
- **Errors are the module's own.** A call that cannot be answered (a timeout, a connection error, a `5xx` after the retries, an open circuit) becomes `503 Eolent.Unavailable`, which the problem details carry with `Retry-After`; the client throws an exception of its own when the call fails, and the application code that uses it catches that and rethrows `EolentUnavailableException(message, cause)`, as `ExternalGrants` in `Eolent.Identity.Application` does with `ExternalGrantsUnavailableException` for the permission service. A `4xx` of the service is mapped to a problem of the module (not found, invalid input). The service's own error body is never passed to the browser (ADR 0022 decision 7), and the log line of the client has no body either.
- **Whose credential.** *B1*, the application's own: a secret setting (section 2). A `global` credential goes only to an address that tenants cannot change; an address that a tenant sets is used only with that tenant's own `tenant` credential (section 3 and ADR 0022 decision 5). If the service decides by person, B1 is wrong: do not send the key and a user id you choose. *B3*, a connection the user made once at a service that does not trust your identity provider: a row of the module per user and service, with the refresh token in an encrypted column ([secrets](secrets.md)), the scopes and the time of the last use, which the user can see and delete; the connect flow runs through the server, so the refresh token never reaches the browser; deleting the row also calls the provider's revocation endpoint when it has one. A secret setting is never user-scoped. *B2*, a token for the service issued on behalf of the user (RFC 8693 token exchange), is not built yet; until it is, use B1 or B3.
- **Audit and idempotency as for any operation.** A stored result is an audited change; an operation with a side effect at the service takes an `Idempotency-Key` and passes one to the service when it accepts it (`request.SetRetryable()` only then, section 1). An answer that does not depend on the person (a register entry for a VAT number) may be cached per tenant for a configured time, so a busy form does not reach the service's limit.
- **Test it like any client** (section 4), and add the test of the failure the screen sees: the operation answers `503` when the stub times out.

# AGENTS.md

Guidance for AI coding agents (and humans) working in this repository.

## What this repository is

The C# reference implementation of Eolent. The specification, the conformance suite and the architecture decisions live in the hub, [eolent/eolent](https://github.com/eolent/eolent). When this code and the specification disagree, the specification wins, and the fix is a pull request in one of the two repositories, not a silent difference.

## Layout

```
Eolent.sln
global.json                 SDK version (rolls forward to the latest feature band)
Directory.Build.props       shared settings, analyzers, package metadata, the one lockstep version
Directory.Packages.props    central package management: every dependency version, only here
allowed-licenses.json       licences ADR 0005 allows; used by the CI licence scan
license-overrides.json      licence of a package whose metadata names none, with the evidence (the project's licence file)
license-ignored-packages.json  packages the scan does not judge: the two Microsoft-licensed binaries that the optional SQL Server package brings. Decision of the maintainer 2026-11-20, recorded in ADR 0005 (rule 2, the rows for Microsoft.Data.SqlClient.SNI.runtime and Microsoft.Identity.Client.NativeInterop; hub PR eolent/eolent#29). Add to it only with an ADR amendment. The architecture tests keep both packages, direct or resolved through packages.lock.json, inside Eolent.Kernel.Data.SqlServer
build/layer-rules/          banned namespaces per module layer (compiler analyzer and architecture tests)
Directory.Build.targets     wires the layer rules into every src project named Eolent.<Module>.<Layer>
.config/dotnet-tools.json   pinned tools (the licence scanner)
src/                        packages (Eolent.Kernel, Eolent.Kernel.AspNetCore, Eolent.Kernel.Data, modules); one folder per project, folder name = project name = package id
tests/                      test projects; Eolent.X.Tests tests Eolent.X
```

Module projects follow ADR 0004 and are always named the same way. A module `identity` is five projects:

```
src/Eolent.Identity/Eolent.Identity.Domain/
src/Eolent.Identity/Eolent.Identity.Application/
src/Eolent.Identity/Eolent.Identity.Contracts/
src/Eolent.Identity/Eolent.Identity.Infrastructure/
src/Eolent.Identity/Eolent.Identity.Api/
```

`Eolent.Identity` is the package that references the layers. Dependencies point inward: `Api` and `Infrastructure` use `Application`, `Application` uses `Domain` and `Contracts`, `Domain` uses nothing of the others. Architecture tests enforce this (see below). The kernel, `Eolent.Kernel`, is a single project directly under `src/`.

### Architecture rules (D3)

`tests/Eolent.Architecture.Tests` (NetArchTest) fails a pull request that breaks the layering. It references every project under `src` by glob, so a new module is covered without editing it.

- **Naming and layout**: every `src` project is `Eolent.*` and lives in a folder of the same name; every test project is `Eolent.X.Tests` with a source project `Eolent.X` (the architecture tests are the one exception).
- **References**: Domain and Contracts reference no other layer; Application references Domain and Contracts; Infrastructure references Application, Domain and Contracts; Api references Application, Infrastructure and Contracts. Another module is used through its `Contracts` project only, and only if its `module.json` lists that module under `dependencies`. The kernel references no module; a module package `Eolent.<Module>` references only its own layers.
- **Banned namespaces per layer** are listed in `build/layer-rules/<Layer>/BannedSymbols.txt` (see its README): the compiler's banned-API analyzer reads them while building, and the tests check the project files and the compiled types against the same lists.
- A new layer project gets the banned-API analyzer package from `Directory.Build.targets`, so run a plain `dotnet restore` once and commit the new `packages.lock.json` files; CI restores with `--locked-mode` and fails on a missing or outdated lock file.
- A module needs an exception only through an ADR in the hub, then a change to the rule file.


## The kernel and modules (D2)

`Eolent.Kernel` composes an application from modules:

- A module is a class in its `Api` project that derives from `EolentModule` (name `<Module>Module`, for example `IdentityModule`). Its manifest is the file `module.json` in the same project, added as `<EmbeddedResource Include="module.json" />`. The manifest is the source of truth for permissions, features, settings, entities, events, operations and errors; code follows it.
- The host calls `services.AddEolent(b => b.AddModule<IdentityModule>().AddModule<TenantsModule>())` once. It loads and validates every manifest (the JSON Schema in `src/Eolent.Kernel/Manifests/Schema`, then the cross-reference rules in `ManifestChecks`), checks the set (dependencies present and in range, no cycles, no duplicate names across modules), and only then calls each module's `ConfigureServices` in dependency order. One `ManifestException` lists every problem, so a broken set stops the application at startup.
- Dependency injection is explicit: a module registers its own services in `ConfigureServices` and exposes them through an `Add<Module>Module(this IServiceCollection)` extension where others need to opt in. No assembly scanning, no marker interfaces. Use `TryAdd*` for services the host may replace.
- `IModuleCatalog` (singleton) gives later code the validated manifests in dependency order.
- The schema copy in the kernel and the example manifests in the tests are copies of the hub's files; the specification wins, so change them there first.

### Events, outbox and unit of work (D4)

- **Ids** are UUIDv7 from `IIdGenerator` (never `Guid.NewGuid()` for an entity or an event).
- **Domain events** (`IDomainEvent`) are raised by an `AggregateRoot` with `Raise(...)` and handled in process by `IHandleDomainEvent<T>`, inside the unit of work, before it saves. A handler may change data and add events to the outbox; all of it is saved or rolled back together.
- **Events for the outside** (spec/events.md) are created with `IOutbox.Publish(type, data)`. `EventEnvelopeFactory` takes the type from a manifest `events` entry that `publishes`, sets `source`, `tenantid` (from the event's entity: none for `tenancy: none`), the actor, `traceparent`, and refuses data that has a property the audit log redacts. Tenant and actor come from `IEventContextAccessor` (`AmbientEventContext.Use(...)` until D5 and D9 set them).
- **Unit of work**: the data layer derives from `UnitOfWorkBase` and implements `SaveAsync`, which must save the changes and the outbox messages in one transaction. `CommitAsync` dispatches domain events first, then saves, and a failure publishes nothing.
- **Delivery** is at least once to in-process `IEventSubscriber`s, by `OutboxDispatcher` (started with `AddEolentOutbox()`, which needs an `IOutboxStore` from the data layer). A subscriber must be idempotent (same `source` and `id` on a redelivery). `IEventDeliveryScope` is where the tenancy layer sets the tenant context for a delivery.
- A manifest event with a relative `dataSchema` needs `builder.Events.SchemaBaseUri`, or `AddEolent` fails at startup.

### Tenancy (D5)

- **Resolution** (`TenantResolver`, spec/tenancy.md) is pure logic over `TenantSignals`; `TenantResolutionMiddleware` (project `Eolent.Kernel.AspNetCore`) reads the `tenant_id` claim, `X-Eolent-Tenant` and the host name, answers errors in problem-details shape, and sets the tenant for the rest of the request. Pipeline order: `UseRouting`, `UseAuthentication`, `UseEolentTenancy`, `UseAuthorization`. The host registers an `ITenantDirectory` (the tenants module does, from D15) and `services.AddEolentTenancy(...)`.
- An endpoint declares `[EolentTenancy(Tenancy.None)]` to opt out; without it an endpoint is tenant-scoped. A `none` operation gets no tenant context at all.
- `ITenantSwitchPolicy` answers whether a host principal may switch tenants. The default denies, so a host principal naming a tenant gets `403 Eolent.Forbidden` until the permission system (D9) supplies the policy.
- **Fail closed**: `ITenantContext.RequireTenantId()` throws `TenantRequiredException`. Jobs, event handlers and migrations set the tenant with `AmbientTenantContext.Use(id)`; outbox deliveries do it from the event's `tenantid` (`TenantEventDeliveryScope`).
- **Data** (`Eolent.Kernel.Data`): derive the context from `EolentDbContext`, implement `ITenantScoped` on every tenant-scoped entity, and call `base.OnModelCreating`. Queries are filtered by the current tenant, rows are stamped on add, a row's tenant is immutable, and passing the `IModuleCatalog` makes the model refuse an entity that disagrees with its manifest. Shared-database mode only (ADR 0006); raw SQL must add the tenant condition itself. The manifest check covers only the entities the context maps, matched by class name inside `Eolent.<Module>.*`. `IgnoreQueryFilters()` bypasses isolation on reads, so the Infrastructure layer bans it (`build/layer-rules`); tests may use it for setup. A query with no tenant throws `TenantRequiredException`, which reaches the client as a 500 until the problem-details middleware of D8 maps it.
- `UseEolentTenancy` throws at startup when it is placed before `UseRouting`.

### Data layer (D6)

- **One application context** derives from `EolentDbContext` and is registered with `services.AddEolentData<TContext>((sp, o) => o.UseEolentPostgreSql(connectionString))` after `AddEolent` and `AddEolentTenancy`. It brings `IUnitOfWork` (`EfUnitOfWork`: domain events, then one `SaveChangesAsync` for the changes and the outbox rows, one transaction) and the `IOutboxStore` for `AddEolentOutbox()`.
- **Modules ship model configuration only**, as `IModuleModel` implementations that the context applies. **The application owns the migrations**: it generates them from the combined model with `dotnet ef` in its own project and applies them with `EolentDatabase.MigrateAsync<TContext>(...)` or a deployment tool. See `docs/data-layer.md`.
- **Tests on a real database**: `tests/Shared/DataContract` holds the isolation and outbox contracts. Each provider has a test project that runs them (in memory, PostgreSQL and SQL Server through Testcontainers and Docker); a new provider adds one derived class and one provider project (`UseEolent<Provider>`). Every test class that needs a real database must carry `[Trait("Category", "Database")]`: the `build` job runs everything else on a runner and filters those out, the `data` jobs run them. Docker must be running for the database tests; CI runs one `data (<database>)` job per tier 1 database. The SQL Server test image is Microsoft's and the Testcontainers module starts it with `ACCEPT_EULA=Y`: running those tests accepts Microsoft's terms for the image.

### Localization (D8)

- Messages follow spec/localization.md: a module lists its resource files in `localization.resources` and embeds them with the manifest path as the logical name (`<EmbeddedResource Include="i18n\**\*.json" LogicalName="i18n/%(RecursiveDir)%(Filename)%(Extension)" />` (with `**` and `%(RecursiveDir)` so that paths below `i18n`, such as `i18n/tenants/en.json`, keep their folder)`); `EolentModule` reads them. `AddEolent` checks every module's files at startup (key grammar and module prefix, balanced braces, every `titleKey` and error `<code>.Title` in the default culture, other cultures only with keys the default has, `Detail` arguments listed in the manifest) and fails with one `ManifestException`.
- `IMessageLocalizer` finds and formats messages (ICU MessageFormat, CLDR plural rules) with the per-key fallback: chosen culture and its parents, tenant default, deployment default, `en`, the module's own default culture. `ChooseCulture(acceptLanguage)` picks the culture of a request; `Localize` returns the text and the culture that supplied it (for `Content-Language`) or null; a message whose argument the caller does not supply is skipped, never shown with a placeholder.
- Platform messages (`Eolent.*`, English) are in `src/Eolent.Kernel/Localization/Platform/en.json`. The tenant and deployment default cultures come from `IDefaultCultureProvider` (fixed `en` unless `AddEolentSettings()` is used, which reads the `Localization.DefaultCulture` setting; see Settings (D9b)).

### Errors and validation (D8b)

- Throw `EolentException` (or `EolentException.NotFound()`, `Forbidden()`, `Unauthenticated()`, `EolentException.Of("Identity.Users.EmailTaken", 409, ("email", email))`) from a use case; `ProblemDetailsMiddleware` (`app.UseEolentProblemDetails()`, first in the pipeline) answers it as `application/problem+json` with `type`, `title`, `status`, `code`, `traceId`, `detail` (when the code has a `Detail` message), the named arguments as extension properties, `Cache-Control: no-store` and `Content-Language`. Title and detail come from `<code>.Title` and `<code>.Detail` of the module's resource files, in the culture of `Accept-Language`. The message of the exception is for the log only.
- Any other exception is `500 Eolent.Internal` with the trace id only (logged); an unreadable body is `400 Eolent.Validation` with an `Eolent.Validation.Malformed` item; an empty error response of the framework (404, 405, 401, 403) gets a problem body, and `Allow` and `Retry-After` stay.
- Validation: validators (FluentValidation, `Eolent.Kernel.Validation`) live in the application layer only, and only the Application layer may reference the bridge (an architecture test refuses every other layer). `result.ThrowIfInvalid()` throws `EolentValidationException` with one item per failure: FluentValidation's rule codes map to `Eolent.Validation.Required/TooLong/TooShort/OutOfRange/Invalid`, a code set with `WithErrorCode` that follows the code grammar (`Identity.Users.PasswordTooWeak`) is kept, and the property path becomes a JSON Pointer (`Lines[2].Quantity` to `/lines/2/quantity`). A response lists at most 100 items and says `errorsTruncated` when it cut some.

### Permissions and features (D9a)

- `IPermissionCatalog` reads the permissions and features of the installed manifests; a permission no module declares does not exist, and checking one throws. `IPermissionChecker` implements spec/permissions.md: **exact match** (a parent grants nothing for its children, nor a child for its parent), the **tenant administrator** as a set computed from the installed modules at check time, **host permissions** held only by host principals (a tenant principal never passes one, whatever the store says), and for an **agent** the intersection of the permissions of the user it acts for and what was granted to the agent explicitly (an agent is never an administrator). Effective permissions are cached for at most 60 seconds (`AuthorizationOptions.CacheDuration`, 30 by default).
- Grants and feature overrides come from stores a host supplies: `IGrantStore` (the identity module, D14) and `IFeatureOverrideStore` (settings and features, D16). `InMemoryGrantStore` and `InMemoryFeatureOverrideStore` are for tests, samples and development. `IFeatureChecker` gives the effective value (override of the right type, else the manifest default, else `false`/`0`/empty) and `RequireEnabledAsync` throws `403 Eolent.FeatureDisabled`.
- Declare what an operation needs with `.RequirePermission("Shop.Orders.Read")`, `.RequireFeature("Shop.Premium")` (tenant-scoped operations only, checked when the endpoint is built) and `.RequireAuthenticatedCaller()` on the endpoint; the manifest `operations` are generated from them (D11). The helpers add an endpoint filter that **fails closed**: if the authorization middleware did not run for the request, the operation is refused (500, the handler is not called), so a host that forgets `UseEolentAuthorization` never serves an unprotected operation. The `[RequirePermission]`, `[RequireFeature]` and `[Authenticated]` attributes are the metadata only and enforce nothing on their own; use the helpers. Pipeline order: `UseRouting`, `UseAuthentication`, **`UseEolentAuthenticationCheck`** (401 before the tenant is resolved), `UseEolentTenancy`, **`UseEolentAuthorization`** (permission 403, then feature 403). The token claims read are `sub`, `tenant_id`, `principal_type` (`agent`) and `on_behalf_of` (`EolentClaims`).
- `services.AddEolentPermissionTenantSwitch()` lets a host principal that holds `Tenants.Tenants.Switch` act within a tenant (replacing the default that lets nobody). `endpoints.MapEolentAccess()` maps `GET /api/v1/me/access` until the identity module takes it over.

### Settings (D9b)

- `ISettings` reads and writes the settings the installed manifests declare. The scope in the manifest decides which levels exist: `global` only the global level, `tenant` tenant then global, `user` user, tenant, then global; the first level with a value wins, then the manifest default, then `false`/`0`/empty. A name no module declares throws, and so does asking for the wrong type. `SetAsync` validates level (400 `/level`), the owner a level needs (400 `/tenantId`) and the value type; a stored value of the wrong type is ignored on read so a bad row never breaks a request. `GetAtLevelAsync` shows what one level holds with no fallback.
- Values live in an `ISettingStore` the host supplies (the settings and features module, D16, over a database); `InMemorySettingStore` is for tests and development. Reads are cached per process for `SettingsOptions.CacheDuration` (30 s): a write through `ISettings` drops the entry at once, a write by another instance is seen within the duration. After a failed store read, uncached reads fail at once for `SettingsOptions.FailureBackoff` (5 s), so a store outage does not add its latency to every request.
- `services.AddEolentSettings()` needs an `ISettingStore` registered before it (it throws at startup otherwise, because error responses depend on it), and also replaces the fixed default culture with `SettingsDefaultCultureProvider`, which reads `Localization.DefaultCulture` (declared by the localization module): the tenant value is step 3 of the culture chain, the global value step 4, `en` when none is a valid tag or no module declares it. Error responses use it through `LocalizationContextFactory`, with a token that a client disconnect cannot cancel and a 2 s limit; if the lookup fails or is slow the error is still written with the fixed `en` default and the failure is logged.

### The localization module (D8c)

- `Eolent.Localization` is the first platform module (projects `.Contracts`, `.Application`, `.Api` and the package `Eolent.Localization`; it has no entities or storage, so no Domain or Infrastructure project). Add it with `builder.AddModule(new LocalizationModule())` and map the operation with `endpoints.MapEolentLocalization()` (`UseEolentTenancy` before it, no authentication needed). Its manifest is `src/Eolent.Localization/Eolent.Localization.Api/module.json`, the same as the hub's `spec/examples/localization.module.json` except for the lockstep version; keep them in step.
- It declares the setting `Localization.DefaultCulture` (scope tenant) that `AddEolentSettings()` reads for the default cultures, and `localizationResourcesGet`: `GET /api/v1/localization/resources/{culture}`, tenancy none, public. The culture comes from the path only (`Accept-Language` and the tenant are ignored): a file of that culture, else of its parent tags, else the deployment default culture, named in `culture` and `Content-Language`. `messages` has every key of every module and the platform with the fallback applied except the tenant step. `ETag` is a content hash (`If-None-Match` gives 304, weak tags and `*` included), `Cache-Control: public, max-age=300`. A value that is not a BCP 47 tag is `400 Eolent.Validation` with an item for the parameter `culture`. The messages are public, so message files must hold no internal wording.

### Audit recording (D10a)

- `services.AddEolentAudit()` (Eolent.Kernel.Data) turns on audit recording: `EfUnitOfWork` asks `AuditChangeRecorder` for the entries of every added, changed or deleted entity whose manifest has `auditing` (the default) and saves the events `audit.entry.recorded` (`audit.host-entry.recorded` for an entity that is not tenant-scoped) in the outbox in the same transaction as the change, so a rolled-back change leaves no entry. It needs the audit module's manifest (it declares the events), or the commit fails and nothing is saved. Without `AddEolentAudit` nothing is audited, and a change saved without the unit of work is not audited either. The audit module (consumer, store) is D10b, the read API D10c, denied, `tenantSwitch`, `read` and action entries D10d.
- The entry is built by `AuditEntryFactory`: the entry `id` is the event id, the actor comes from the event context (user, agent with `onBehalfOf`, system; `level: host` when `ICallerAccessor` says the caller is a host principal), `traceId` is the current trace (a new one outside a request), `resource.type` is `<Module>.<Entity>` and `resource.id` the key as text (absent for a composite key and for a key the database generates, which has no value yet when the entry is written). The change set names properties as the API does (camelCase JSON pointers), skips shadow properties, the tenant stamp and concurrency tokens, lists on create only the properties that have a value, on update only the ones that changed (old and new, JSON `null` kept), and records a secret property (name ending in `password`, `secret`, `token`, `apikey`, `privatekey` or `hash`, the last one an addition to the specification so a stored password hash is never recorded (events keep the specification's rule without `hash`, so an event with a `contentHash` is still accepted), or listed in the manifest's `sensitiveProperties`) as `redacted` with no values. An entity implementing `ISoftDeletable` records `IsDeleted` false to true as `delete` and true to false as `restore` (the kernel does not hide deleted rows from queries yet). `AuditOptions.MaxChanges` (100) cuts a long change set and sets `changesTruncated`. The `operation` field is not filled yet (D10d). The tests validate every entry against the hub's `audit-entry.schema.json` (a copy in `tests/Eolent.Kernel.Data.Tests`).

### The audit module (D10b)

- `Eolent.Audit` (Domain, Application, Infrastructure, Api, package) consumes the audit events and writes the log. Add `new AuditModule()` to `AddEolent`, call `AddEolentAudit()` and `AddEolentOutbox()`, and give the application's context the module's `IModuleModel` (`AuditModel`, tables `eolent_audit_entries` with a tenant filter and `eolent_audit_host_entries`; the application's migrations create them). Its manifest declares the permission `Audit.AuditLogs.Read`, the entities and the events; the two read operations are added to it with the endpoints in D10c, so the manifest does not claim operations that are not served yet.
- `AuditConsumer` handles `audit.entry.recorded` and `audit.host-entry.recorded` in the delivery scope of the outbox dispatcher (the tenant of the event is the ambient tenant, so the row is stamped and filtered by it). It checks the whole entry against the hub's `audit-entry.schema.json` (a copy is embedded in the module) and then against the envelope: entry id = event id, `tenantId` = `tenantid` of the event, none for a host entry, the required fields and enumerations; anything else throws, so the dispatcher retries and then keeps the message as **dead** in the outbox (the dead-letter store) and logs an **error** ("kept as dead"), which is the alert. `IAuditStore.AppendAsync` is insert-only and idempotent on the id (a redelivery or a race is ignored); an entry of another tenant with the same id fails on the key and is refused.
- Entries are append-only through the data layer: `AuditRecord` implements `IAppendOnly`, and `EolentDbContext` refuses to save a changed or deleted `IAppendOnly` row. That guards tracked changes only; a bulk `ExecuteUpdate` or `ExecuteDelete`, or SQL run by hand, is not stopped by it, so a deployment should also withdraw UPDATE and DELETE on the two audit tables from the application's database user (the retention job of D17 gets its own account or path). Removal at the end of retention (D17) will be a separate, explicit path. The entry is stored as the filterable columns plus the whole entry JSON, exactly as the event carried it. The columns have the lengths of `AuditLimits` (200 for the operation, resource type and resource id, 64 for the trace id): the recorder leaves out a resource id that is longer, and the consumer refuses an entry that exceeds them with a clear reason, so a database error never decides. The store and the reader are run against real PostgreSQL and SQL Server by `tests/Shared/AuditContract` (the idempotent insert and its race, another tenant's id, the column limits, a 50 KB entry, keyset paging with entries of one instant, filters); the database fixtures build the schema from the model with `AuditModel`.

### The audit read API and list queries (D10c)

- `endpoints.MapEolentAudit()` (Eolent.Audit.Api, with `AddEolentListQueries()`) maps `GET /api/v1/audit-logs` (`auditAuditLogsList`) and `GET /api/v1/audit-logs/{id}` (`auditAuditLogsGet`): tenant-scoped, permission `Audit.AuditLogs.Read`, `Cache-Control: private, no-store`, and no operation that writes. The item is the entry exactly as stored. An id of another tenant, a missing id and a value that is not a UUID all give the same `404 Eolent.NotFound`. The list is newest first (`sort=occurredAt` reverses it), pages by keyset on `(occurredAt, id)`, and filters by `occurredAt` (range), `actor.id`, `actor.type`, `onBehalfOf.id`, `kind`, `outcome`, `operation`, `resource.type`, `resource.id` and `traceId`, each a comma list meaning any of. `q` is refused (the log is not searchable).
- `ListQueryParser` and `ListCursorCodec` (Eolent.Kernel.AspNetCore) are the reusable part, for every list operation (spec/api-conventions.md section 5): `ListQuerySpec` declares the filterable properties (type text, UUID or timestamp, range or not), the sortable ones and the default order; `Parse` returns the typed request or throws `400 Eolent.Validation` with an item for each parameter that is not valid (`limit` 1 to 200, `includeTotal`, `sort`, `q`, `filter[...]`, a range operator on a property that does not allow it): nothing is silently ignored. Cursors are ASP.NET Core data protection payloads, time-limited (1 hour), bound to the operation, the sort, the filters and the search, so a changed, expired or replayed-under-another-order-or-filter cursor is `400` for `cursor`; a timestamp property is filtered by range operators only (an equality value is refused, never ignored); deployments with several instances must share the data protection keys.

### Denied entries and the actor of requests (D10d)

- **The actor of a request.** `UseEolentAuthorization` now sets the event context from the caller for the rest of the request (`CallerEvents.ContextOf`: a person or host operator is a `user` actor, an agent is an `agent` acting for its user, nobody is `system`) and the current `operationId` (`AmbientAuditOperation`). Before this, events and audit entries made in a request had the system as actor. The audit entries of changes carry the `operation` field.
- **Denied entries** (spec/audit.md section 1). When the permission check fails (`Eolent.Forbidden`) or a gated feature is off (`Eolent.FeatureDisabled`), the middleware asks `IDeniedAuditRecorder` (registered by `AddEolentAudit`) to record the attempt, then rethrows: the response is the ordinary refusal. The entry has `outcome` `denied`, the `kind` of the attempted operation (GET read, POST create, POST under `/actions/` action, PUT and PATCH update, DELETE delete), the caller as actor (`level: host` for a host principal), the resolved tenant (a host entry when there is none), `operation`, and `resource.type` from the operation's manifest entity but **no resource id**: whether an id is visible is not looked up for a refused request, so the entry cannot reveal it. Recording is best effort: it never throws, is bounded to 3 seconds, logs a warning when the entry is lost, and does not retry.
- The entry is written with `IOutboxWriter` (`EfOutboxWriter`, registered by `AddEolentData`): a new scope and context, a transaction of its own, independent of the request's unit of work. **Rate limit**: `DeniedAuditLimiter` records at most `AuditOptions.DeniedPerMinute` (30) entries per actor per minute across all tenants and counts the rest; when the window has ended, the actor's next denied attempt first gets one **summary** entry (outcome `denied`, `suppressed` = the number not recorded, the tenant, kind and operation of the last one, no resource) and starts a new window. There is no timer, so a count that no later attempt closes is lost, and a window nobody closed is forgotten after 15 minutes.
- Not in D10d: refused and accepted `tenantSwitch` entries and their 503 (D10e), `action` entries for custom actions (D10f), and `auditReads` (still refused at load, support is optional in 0.1).

## Rules

1. Warnings are errors. Do not suppress an analyzer to make the build pass; fix the code, or discuss a change in `.editorconfig` in its own pull request.
2. Target `net10.0`. One version number for all packages (`Version` in `Directory.Build.props`), SemVer, prerelease tags `-alpha.N`, `-beta.N`, `-rc.N` (ADR 0004).
3. A new NuGet dependency must be permissive (Apache-2.0, MIT, BSD or similar, ADR 0005). Add its version to `Directory.Packages.props` only, never in a project file. The `licences` check in CI fails on a licence that is not in `allowed-licenses.json`; do not add a licence there without a decision in the hub.
4. Third-party types stay out of public module contracts where a thin abstraction is practical (ADR 0005, rule 3).
5. Sign off every commit (`git commit -s`); the DCO check rejects unsigned commits.
6. Never commit secrets, credentials, tokens or personal data.
7. Keep pull requests small and tied to one plan item.

## Checks before proposing a change

```bash
dotnet build            # warnings are errors
dotnet test
dotnet tool restore && dotnet restore && dotnet nuget-license -i Eolent.sln -t -a allowed-licenses.json -mapping license-url-mappings.json -override license-overrides.json -ignore license-ignored-packages.json -o Table
```

CI runs the same three on every pull request (`build`, `licences`, and `DCO sign-off`).

# Plan: the tenants module (D15)

Status: proposed 2026-11-25. Item D15 of the implementation plan and part of blocker B1 of the go-live plan (`GO-LIVE-PLAN.md` in the strategy repository, W1). It is built before the identity module (D14a, `docs/plans/identity-module.md`), which depends on it.

## Why

Today a tenant exists only as a line of configuration: the sample hosts and the `eolent-saas` template read tenants from `appsettings.json` through `ConfiguredTenantDirectory` and a `TenantsStandInModule` that only declares the host permissions. Nobody can create, rename or suspend a tenant of a running application. A developer who has followed the getting-started path ends at "edit the configuration and restart", which fails the stranger test of the go-live plan.

The contract already exists (`spec/tenancy.md` section 1 and the example manifest `spec/examples/tenants.module.json` in the hub). This plan builds it.

## Scope

In scope:

- The module `tenants` (package `Eolent.Tenants`, the five layers of ADR 0004): the `Tenant` entity, the operations to list, read, create, rename, change the slug of, suspend and reactivate a tenant, the events, the manifest and the host permissions.
- The `ITenantDirectory` implementation over the database (used by tenant resolution), with a short cache.
- The first tenant of a new installation (`Tenants:Bootstrap`), so a developer's first run has a tenant to log in to.
- Replacing the stand-ins in `templates/eolent-saas`, `samples/erp` and `samples/minimal`.
- Optionally, a first administrator for a new tenant, handed to the identity module through an event (see "The first administrator").

Out of scope, with the owner:

- Users, roles and who may call the operations: the identity module (D14a). Until it exists a host keeps its `IGrantStore` (configured or in memory) and gives the host operator the `Tenants.*` permissions.
- Per-tenant settings and feature overrides: the settings and features module (D16). The plan item D15 mentions them; they are D16 because the kernel already has the `ISettingStore` and `IFeatureOverrideStore` seams and an admin screen for them (R9) is one module with its own permissions. Decision to confirm (question 1).
- Deleting or erasing a tenant: not in 0.1. Suspension keeps the data. A deletion needs a retention and export story that is not designed (question 2).
- Schema-per-tenant or database-per-tenant (D20, ADR 0006): the module stores one row per tenant in the shared database and does not care how the tenant's own data is isolated.

## The entity

`Tenant`, `tenancy: none` (the tenants module is a host-level module), audited, versioned (`IVersioned`, so the operations use `If-Match`), no soft delete.

| Property | Type | Rule |
|---|---|---|
| `Id` | uuid | UUIDv7 from `IIdGenerator`. Immutable, never reused (a tenant is never deleted, so a row never goes away) |
| `Slug` | string 3 to 63 | Lower case letters, digits and hyphens, not starting or ending with a hyphen (`spec/tenancy.md` section 1). Unique. Not one of `TenancyOptions.ReservedLabels` |
| `Name` | string 1 to 200 | Display name |
| `Status` | `active` or `suspended` | New tenants are `active` |
| `SuspendedAt` | timestamp, nullable | Set by suspend, cleared by reactivate. Informational |
| `CreatedAt`, `UpdatedAt`, `Version` | | As the other modules (`CreatedAt` immutable, `Version` set by the data layer, both ignored by the audit diff) |

Table `tenants_tenants`, unique index on `Slug`. A second table `tenants_released_slugs` (`Slug`, `ReleasedAt`, unique on `Slug`) records every slug that a rename gave up; a slug is **not available** to a new tenant or a rename while its `ReleasedAt` is younger than `TenantsOptions.SlugReuseCooldown` (unset by default, in which case it is `max(60 seconds, DirectoryCacheDuration + 30 seconds)`, so the largest allowed cache duration of 60 seconds gives 90 seconds; an explicit value below `DirectoryCacheDuration` plus 30 seconds is refused by the options validator). The reason: another instance may still map the old slug to the renamed tenant for the cache duration, and a new tenant created with that slug in that window would receive requests meant for the old one. The tenant that released a slug may take it back at once (its own entry is invalidated by the same change). A row older than the cooldown is deleted when the slug is taken or by the next release of the same slug. A race of two creates with one slug ends in the unique index; the data layer translates it (`UniqueViolationException`, platform since eolent-dotnet#46) and the use case answers `409 Tenants.Tenants.SlugTaken`, the code that the hub example already declares.

## Operations

All operations are `tenancy: none` and need host permissions. A host principal calls them with no tenant context (they are not acts within a tenant). Paths follow the API conventions.

| Operation | Method and path | Permission | Notes |
|---|---|---|---|
| `tenantsTenantsList` | `GET /api/v1/tenants` | `Tenants.Tenants.Read` | `EolentList` (keyset paging newest first, `q` on slug and name compared without regard to case and paged like the list, `filter[status]`; other sorts are not built in step 1) |
| `tenantsTenantsGet` | `GET /api/v1/tenants/{tenantId}` | `Tenants.Tenants.Read` | `EmitsETag` |
| `tenantsTenantsCreate` | `POST /api/v1/tenants` | `Tenants.Tenants.Create` | Not `Idempotent` (built step 1: the platform's idempotency store is tenant-scoped and these operations have no tenant; the unique slug makes a repeat a 409). Body: `slug`, `name`, optional `administrator: { email }`. `201` with `Location` |
| `tenantsTenantsUpdate` | `PATCH /api/v1/tenants/{tenantId}` | `Tenants.Tenants.Update` | Merge patch of `name` and `slug`, `RequiresIfMatch`. Changing the slug changes the host name that selects the tenant; a slug that is taken, reserved or still in its cooldown (below) is refused; the old slug becomes available after the cooldown (a redirect from an old slug is not built, question 3) |
| `tenantsTenantsSuspend` | `POST /api/v1/tenants/{tenantId}/actions/suspend` | `Tenants.Tenants.Suspend` | Idempotent by state: suspending a suspended tenant is `200` with no change and no event |
| `tenantsTenantsReactivate` | `POST /api/v1/tenants/{tenantId}/actions/reactivate` | `Tenants.Tenants.Suspend` | Same |

Permissions (all `scope: host`): the example manifest's `Tenants.Tenants` (group) and `Tenants.Tenants.Switch` (parent `Tenants.Tenants`) stay as they are; the module adds `Tenants.Tenants.Read`, `.Create`, `.Update` and `.Suspend`, each with parent `Tenants.Tenants`. The group permission is not checked by an operation; it exists for the admin screen's grouping. The hub example manifest checks `Tenants.Tenants` on the list operation, which would contradict "exact match"; this plan changes the hub example to `Tenants.Tenants.Read` in a small hub pull request (dependency of the first implementation PR, question 4).

Errors: the manifest declares **one** module code, `Tenants.Tenants.SlugTaken` (409, argument `slug`; also the answer to a unique-index conflict). A slug that is too short, has bad characters or hyphens at the ends, is reserved by `TenancyOptions.ReservedLabels` or is in its cooldown is a validation problem: `400 Eolent.Validation` with an `Eolent.Validation.Invalid` item on `/slug` whose message names the reason; no further module code exists. A change of a tenant that does not exist is `404`, the standard code. There are no tenant-scoped errors because the tenant of the request is not involved.

## Events

Published through the outbox in the same transaction as the change (`IOutbox.Publish`), entity `Tenant` (so the envelope has no `tenantid`; the subject is the tenant id):

| Event | When | Data |
|---|---|---|
| `tenants.tenant.created` | create | `tenantId`, `slug`, `name`, and `hasAdministrator` (a boolean). **The email is not in the event** |
| `tenants.tenant.updated` | rename or slug change | `tenantId`, `slug`, `name` |
| `tenants.tenant.suspended` | suspend | `tenantId` |
| `tenants.tenant.reactivated` | reactivate | `tenantId` |

**The administrator's email never enters the outbox.** The create use case stores it in the table `tenants_pending_administrators` (`TenantId`, `Email` marked sensitive, `CreatedAt`) in the same transaction as the tenant, and the event says only `hasAdministrator: true`. `Eolent.Tenants.Contracts` offers `ITenantAdministratorHandover` (`FindAsync(tenantId)` returns the email or null, `CompleteAsync(tenantId)` deletes the row); the identity module's subscriber reads the address through it, creates the invitation, then calls `CompleteAsync`. A row is therefore alive only between the creation of a tenant and the consumption of the event, normally a second. Two safeguards bound it: a row older than `TenantsOptions.PendingAdministratorLifetime` (default 24 hours) is deleted at startup and when a tenant is created, and the table is read by no API operation (database administrators only). The audit log does not hold it (the request body is not logged), and a tenant deletion, when designed, deletes the row with the tenant. Question 5 records this.

Each has a `dataSchema` under `events/` (JSON Schema, hub rules), checked by the manifest tests.

## The directory

`TenantDirectory : ITenantDirectory` reads `FindByIdAsync` and `FindBySlugAsync` from the store. Tenant resolution calls it on every request, so:

- A cache entry per id and per slug, `TenantsOptions.DirectoryCacheDuration` (default 10 seconds, at most 60). **Invalidation names every key a change touches**: the use cases that change a tenant drop the entry of its id, of its **old** slug and of its **new** slug on this process (so the old slug cannot keep resolving to the renamed tenant on this process), and the negative entries for those slugs. The cache keeps a **generation number** per process that every invalidation increments; a read stores its result only if the generation is the one it had when the read started, so a read that began before a suspension and ends after the invalidation cannot put the old `active` value back.
- **Bound for other instances.** Another instance sees a change within the cache duration, so a suspended tenant may still be served there for up to 10 seconds, and a slug that moved may resolve to the old tenant for up to 10 seconds, which is why the old slug cannot be taken by another tenant during the cooldown. This is a tenant state change and not a grant change, so the 60 seconds of the permission contract is not the argument: the bound is the module's own, it is documented in `AGENTS.md`, it can be set to 0 (no cache) by a deployment that wants a suspension at once at the price of a database read per request, and the plan accepts 10 seconds for the default because a suspension is an administrative action, not an emergency stop of a request already authenticated and authorised against that tenant.
- A miss is cached too, for 2 seconds, so a flood of requests naming an unknown slug does not reach the database each time (the answer for an unknown tenant is the same either way).
- The store is read with `tenancy: none` data, so there is no query filter and no tenant is needed. `AddTenantsModule()` registers the directory with `services.Replace(ServiceDescriptor.Singleton<ITenantDirectory, TenantDirectory>())`, which removes any earlier registration (for example `ConfiguredTenantDirectory`), and a test resolves `ITenantDirectory` from a host that registered the configured one first. Step 2 also deletes the host-side registration in the template and the samples, so the replacement is a safety net and not the way the directory gets chosen.

**Fail closed.** If the store throws, resolution does not guess: the request is rejected and nothing tenant-scoped is served. Today the kernel turns the exception into a `500` problem; a `503 Eolent.ServiceUnavailable` with `Retry-After` is the better answer and is a platform follow-up recorded as question 7. A test makes the store throw and asserts that the request fails, that no handler ran and that no cache entry was written for the failure.

## The first tenant (bootstrap)

`Tenants:Bootstrap:Slug`, `Tenants:Bootstrap:Name` and `Tenants:Bootstrap:AdministratorEmail` in the configuration, and `Tenants:Bootstrap:Enabled` (default **false**; the template's development settings and the samples set it to true, a production deployment sets it deliberately, on its first start). When it is enabled, at startup, and when the `tenants_tenants` table exists and holds no row, the module creates this tenant through the same use case as the API (so the event is published), with `administrator.email` set from `Tenants:Bootstrap:AdministratorEmail`, so the identity module's subscriber creates the first invitation and the first run has an account to sign in with; the email is **required when the table is empty** and a missing value stops the startup with a message naming the setting. The id comes from `Tenants:Bootstrap:Id` when given (a deployment that must keep a fixed id, for example the hub's fixture ids) and a new UUIDv7 otherwise. **Startup order:** it runs after the application has applied its migrations (`EolentDatabase.MigrateAsync`, or `EnsureCreated` in development) and before the host accepts requests. If the `tenants_tenants` table does not exist the startup **fails** with a message that says to apply the migrations (the module never creates tables itself). It is the only way a tenant comes into existence without a host operator, and it exists so that the first run of the `eolent-saas` template has a tenant to sign in to.

- **Several instances starting at once.** Two instances can both see an empty table. The loser gets the unique-index conflict (`Tenants.Tenants.SlugTaken`, or a duplicate id); **a conflict during bootstrap counts as success only if the row that won is the bootstrap tenant**: after a conflict the loser re-reads by slug and succeeds only when a tenant with that slug exists and, when `Tenants:Bootstrap:Id` is set, has that id; a tenant with the slug but another id (or a duplicate id with another slug) is a configuration conflict and **stops the startup**. A success is logged at information level, and only the instance whose insert committed publishes the event, so there is exactly one `tenants.tenant.created`.
- **When it is not empty, nothing happens**, and in particular `Tenants:Bootstrap:AdministratorEmail` is **not used**: an invitation is sent only by the instance that created the tenant. Putting an email in the configuration of an installation that already has tenants therefore does nothing.
- **A bootstrap that fails** for any reason other than that conflict (the database is unreachable, the slug is invalid or reserved) **stops the startup** with a message naming the setting, so a misconfiguration is not discovered later as a tenant that does not exist.

## The first administrator

The permission contract says the first administrator is assigned when the tenant is created (`spec/permissions.md` section 2). The identity module owns users and roles and depends on this module, so this module cannot call it. The create operation takes an optional `administrator.email`; the address is kept in `tenants_pending_administrators` (see Events) and the event says `hasAdministrator`; the identity module's subscriber reads it through `ITenantAdministratorHandover`, creates the tenant's built-in administrator role and an invitation for that email in the new tenant (identity plan, step I-1). The creation of the tenant and the appearance of its administrator are therefore **eventually consistent** (delivery of the outbox, normally within a second). The caller of create gets no administrator id back. Decision to confirm (question 6).

A host without the identity module has no subscriber: the pending row is deleted by the 24-hour lifetime rule, and the field has no other effect.

## Layers and files

`src/Eolent.Tenants/` with `.Domain` (`Tenant`, `TenantSlug` value rules), `.Contracts` (`ITenantLookup` for modules that need a tenant's name or slug: `FindAsync(tenantId)` returning a summary; the event types), `.Application` (`TenantService`, validators, `ITenantStore`, `TenantsOptions`, the cache), `.Infrastructure` (`TenantsModel : IModuleModel`, `EfTenantStore`), `.Api` (`TenantsModule`, `TenantEndpoints`, `module.json`, `i18n/en.json` and `cs.json`, `events/*.schema.json`), and the package `Eolent.Tenants`. Tests in `tests/Eolent.Tenants.Tests` (use cases against an in-memory store, manifest and OpenAPI checks, HTTP tests with the test token issuer), the data contract for the unique slug on PostgreSQL and SQL Server.

The module is a template-conformant module: `AGENTS.md` and `llms.txt` of its own, `Eolent.sln` entries, lock files committed.

## Order of work (each step is one pull request, merged on green before the next)

1. **Skeleton and the entity** (this plan's first implementation PR): the five layer projects, `Tenant`, the store, the service (create, get, list, update, suspend, reactivate), validators, endpoints, manifest with operations generated by the repository's own update step, events with schemas, localization files, the unique-slug data contract. No host change yet. Requires the small hub change of question 4 (permission on the list operation) or a deliberate divergence noted in the manifest test.
2. **Directory, bootstrap and the hosts**: `TenantDirectory` with the cache, `Tenants:Bootstrap`, `AddTenantsModule()`/`MapEolentTenants()`, the `eolent-saas` template and the two samples switched from the stand-in, `ConfiguredTenantDirectory` and `TenantsStandIn` removed, the template CI job (`template`, `templates-external`) green, the sample host's conformance run unchanged (the fixture tenants come from the bootstrap with fixed ids, plus a second one created at start-up by the sample).
3. (Later, with the admin UI, R8) the tenants admin screens in `eolent-react`.

## Tests that prove it

- Use cases: slug rules (length, characters, hyphens at the ends, reserved labels), a taken slug, create then get and list, rename, the old slug is held for the cooldown and then freed, suspend and reactivate are idempotent and publish one event each, `If-Match` mismatch is `412`, a repeated create of a slug is a `409`.
- Data (both databases): the unique index; the race of two creates yields one tenant and one `409`.
- HTTP: a host operator with the permissions can do every operation with no tenant; one without gets `403 Eolent.Forbidden`; a tenant principal gets `403`; a suspended tenant: its user gets `403 Eolent.TenantSuspended` on a tenant-scoped operation and a host operator with `Tenants.Tenants.Switch` still acts within it (the existing kernel behaviour, exercised end to end with the real directory); the directory sees a suspension within the cache duration (a test with a short duration).
- Cache: `DirectoryCacheDuration` of 0 sees a suspension on the very next request.
- Cache: a slug change drops the old and the new slug entries (a second tenant takes the old slug at once and resolves to itself), a read that started before a suspension cannot repopulate the cache after it (a test with a gate in the store), a miss is cached for 2 seconds, a duration of 0 reads every time, the replacement registration wins over a host's configured directory, a failing store fails the request and caches nothing.
- Pending administrator: the row is created with the tenant, `FindAsync` returns it, `CompleteAsync` deletes it, a row older than the lifetime is deleted at startup, and the email appears in no outbox row or event (a test reads the outbox).
- Slug cooldown: a released slug is refused to another tenant inside the cooldown and accepted after it, the same tenant can take it back, the options validator refuses a cooldown shorter than the cache duration plus 30 seconds.
- Bootstrap: a missing administrator email on an empty table stops the startup, a conflict with another tenant's slug stops it, a conflict with the same tenant does not.
- Bootstrap: disabled by default does nothing; enabled on an empty table creates the tenant with one event; two instances at once end with one tenant, one event and no failed start; a non-empty table is left alone and the administrator email is not used; an invalid slug stops the startup.
- The manifest is valid, its `operations` equal the code (`--manifests=check`), the OpenAPI description passes the hub's conformance checks.
- Architecture tests pass without an exception.

## Open questions (each says what the build does meanwhile)

| # | Question | What the build does meanwhile |
|---|---|---|
| 1 | Per-tenant settings and features are D16, not D15 | D16 owns them |
| 2 | No tenant deletion in 0.1 | Suspension only |
| 3 | A slug change breaks bookmarks of the old host name: keep a redirect for the old slug? | No redirect; the old slug is held for the cooldown (60 seconds) and then free |
| 4 | The hub example manifest checks `Tenants.Tenants` on the list; the module needs a `.Read` child | Hub example changed in a small pull request first |
| 5 | The administrator email is kept in `tenants_pending_administrators` until the identity module consumes it (24 h at most), never in the event or the outbox | As stated |
| 6 | The first administrator appears eventually, not in the create transaction | Accepted |
| 7 | A directory failure should be `503` with `Retry-After`, not `500` (a kernel change) | `500`, fails closed |

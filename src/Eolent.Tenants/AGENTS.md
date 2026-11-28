# AGENTS.md: the Tenants module

Guidance for AI coding agents (and humans) working on this module. Read the repository's root `AGENTS.md` first; this file only adds what is specific to the module.

## What the module is

Tenant management for the host operator of a deployment: the `Tenant` entity (id, slug, name, status), the operations to list, read, create, rename, change the slug of, suspend and reactivate a tenant, four events, and the lookups other modules use. It is **host-level**: its entities have manifest tenancy `none` and its operations need host permissions (`Tenants.Tenants.*`, scope `host`) and no tenant. The design, the decisions and the open questions are in [docs/plans/tenants-module.md](../../docs/plans/tenants-module.md); the contract it implements is the hub's `spec/tenancy.md`.

Built: the entity, the use cases, the operations, the events, the slug cooldown, the pending first administrator and its hand-over (`ITenantAdministratorHandover`), the database-backed `ITenantDirectory` (`TenantDirectory`, with its cache and its invalidation), the bootstrap of the first tenant (`Tenants:Bootstrap`) and `TenantProvisioner` for samples and tests. `GET /api/v1/me/access` is served by the identity module (`identityMeAccessGet`); a host with the tenants module and no identity module has no such endpoint.

Decisions of the build (to confirm):

- **No `Idempotency-Key` on create.** The platform's idempotency store is tenant-scoped and these operations have no tenant (a request fails with a tenant-required error). The unique slug makes a repeated create a `409 Tenants.Tenants.SlugTaken`. Idempotency for host-level operations is a platform follow-up.
- **A slug in its cooldown is `409 Tenants.Tenants.SlugTaken`, a reserved or malformed slug is `400` validation** on `/slug`.
- **The administrator's e-mail** is stored in `tenants_pending_administrators` and read through `ITenantAdministratorHandover`; it is never in an event or the outbox. A row older than `Tenants:PendingAdministratorLifetime` (24 hours) is deleted by the next create that names an administrator.
- **Settings** (section `Tenants`): `DirectoryCacheDuration` (default 10 s, 0 to 60 s; another instance sees a suspension within it, 0 reads every time), `SlugReuseCooldown` (default `max(60 s, cache + 30 s)`), `PendingAdministratorLifetime`, and `Bootstrap` (`Enabled`, `Slug`, `Name`, `AdministratorEmail`, `RequireAdministrator`, `Id`). A wrong value stops the startup.
- **The directory replaces a registered one** (`services.Replace`): a host that registers its own `ITenantDirectory` *after* `AddEolent` wins, so a host with this module registers none. Tenants are never cached negatively for more than 2 seconds, and a change made by this process drops the entries of the old and the new slug and bumps a generation, so a read that began before the change cannot put its stale result back.
- **Bootstrap** runs as a hosted service at startup, after the application's migrations, and does nothing unless enabled and the table is empty; it needs `Tenants:Bootstrap:AdministratorEmail` unless `Tenants:Bootstrap:RequireAdministrator` is false (an application without the identity module, which signs people in itself); a conflict with a tenant that is not the configured one, a missing table or a reserved slug stops the startup with the setting named. Samples and tests that need tenants with fixed ids call `TenantProvisioner.EnsureAsync`.

## Layout

| Project | Holds | May use |
|---|---|---|
| `Eolent.Tenants.Domain` | entities and their rules | the kernel |
| `Eolent.Tenants.Contracts` | what other modules may use: lookups and events | nothing |
| `Eolent.Tenants.Application` | use cases, validators, store interfaces | Domain, Contracts, the kernel |
| `Eolent.Tenants.Infrastructure` | the EF Core model and stores | Application, Domain, Contracts |
| `Eolent.Tenants.Api` | `module.json`, `TenantsModule`, endpoints | Application, Infrastructure, Contracts |
| `Eolent.Tenants` | the package that references the layers | |

Architecture tests (`tests/Eolent.Architecture.Tests`) and the banned-API analyzer fail a build that breaks these rules. Another module is used through its `Contracts` project only, and only if `module.json` lists it under `dependencies` (ADR 0009).

## How to add things (do it in this order)

1. **A property of an entity**: Domain (the property), Infrastructure (`TenantModel`: type, length, index), Application (the validator and the DTOs), Api (the response record and the endpoint). Update the PRD requirement and the ERD first.
2. **A new entity**: run `eolent entity add <Entity> --module Tenants --field name:string:required ...` (it writes the files of all layers, the registration, the endpoint mapping, the permissions and the manifest, and runs the tests; `--dry-run` shows the steps; `--json` for an agent), then `eolent migrations add`. Do it by hand only for what the command cannot do (references, rules, events). The entity name in `module.json` must match the class name; a tenant-scoped entity must implement `ITenantScoped`.
3. **An operation**: declare it once with `EolentOperation` in `TenantEndpoints`, add its permission to `module.json`, then run the module's tests with `EOLENT_UPDATE_MANIFESTS=1` (they rewrite `operations`), build, and run them again.
4. **An event**: add it to `module.json` (`events`, direction `publishes`, with `entity`), and create it through `IOutbox.Publish` inside the use case so it is saved with the change.
5. **A permission or feature**: only in `module.json`, with the module's PascalCase prefix; check it with `RequirePermission` on the endpoint.

## Rules that are easy to break

- Never use `Guid.NewGuid()` for an entity or an event; use `IIdGenerator`.
- Never write `TenantId` yourself, and never use `IgnoreQueryFilters()` outside tests (the Infrastructure layer bans it).
- Never set `Version` yourself; the data layer does. A change endpoint must call `CheckIfMatch` before it looks at the body.
- Do not reference another module's tables, entities or Infrastructure. Use its `Contracts` lookups, and keep only its ids in your tables.
- A document that must not change after it is issued takes a snapshot of what it needs from other modules (ADR 0009, rule 4).
- The module ships no migrations: the application owns them (`docs/data-layer.md`).

## What the platform does for you (so you do not write it again)

- **Idempotency**: `.Idempotent()` on an endpoint makes the platform read the `Idempotency-Key`, replay the stored response for a repeat, and refuse a reused key with another body. The claim is saved in the same transaction as the work, which is why a use case must save through `IUnitOfWork.CommitAsync`: an idempotent endpoint whose use case saves any other way is not protected (the platform logs a warning).
- **Concurrency**: `.RequiresIfMatch()` and `.EmitsETag()` declare the contract; the endpoint calls `CheckIfMatch` and `SetETag`, the data layer sets `Version`.
- **Tenant isolation, audit and the outbox** come from the data layer and the unit of work.

## Tests

`dotnet test tests/Eolent.Tenants.Tests`. Write the rules as tests of the use cases with the store replaced by a list in memory (see `TenantServiceTests`); add a test on a real database for anything the database enforces (unique indexes, constraints) in the data tests of the repository. Name each test after the PRD requirement it checks.

The store tests of the template run on the in-memory provider: they do not check how a query is translated or how the database compares text and ids. Text search (`Contains`) follows the database collation: on SQL Server it is usually case-insensitive and on PostgreSQL case-sensitive, so decide the rule you want and normalise in the store. The repository's data tests check the patterns the template uses (paging by sort value and id) on a real PostgreSQL and SQL Server (`KeysetPagingContract`); add a test there for any other query shape you introduce.

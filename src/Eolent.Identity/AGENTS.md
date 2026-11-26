# AGENTS.md: the Identity module

Guidance for AI coding agents (and humans) working on this module. Read the repository's root `AGENTS.md` first; this file only adds what is specific to the module.

## What the module is

The users of a tenant, its roles, the permissions of its roles and who holds them (the plan is [docs/plans/identity-module.md](../../docs/plans/identity-module.md), the contract is the hub's `spec/permissions.md`). It does **not** store passwords, run a login page or issue tokens: an external identity provider (ZITADEL in the reference setup) authenticates people, and this module says who they are inside Eolent and what they may do. It supplies the grants the permission checker reads (`IdentityGrantStore` replaces the `IGrantStore` a host registered before it) and serves `GET /api/v1/me/access` (`identityMeAccessGet`, mapped by `MapEolentIdentity()`).

Built in step I-1 of the plan: `Principal`, `Role`, `RoleGrant`, `RoleAssignment` (all tenant-scoped), 16 operations (users: list, get, invite, update, disable, enable, assign and unassign a role; roles: list, get, create, update, delete, add and remove permissions; the permission catalogue), the built-in tenant administrator role, the subscriber of `tenants.tenant.created`, and the development seed. Built in step I-2: **sign-in**. `IdentitySignInTransformation` (an `IClaimsTransformation`) turns the validated token of the provider into the claims the kernel reads: it replaces `sub` (the provider's own id of the person) by the Eolent principal id of the person in the tenant that the token's tenant claim names, and keeps the original as `idp_sub`. `SignInResolver` decides, in order: the principal bound to the issuer and subject (disabled: refused); an invitation of the person's **verified** e-mail address, which is bound (`identity.user.activated`); with `Identity:AutoProvision` on, a new user with no role, at most `Identity:AutoProvisionLimitPerMinute` (60) per tenant per minute per instance. Anybody else, a token with no tenant claim or one that is not a UUID, and an agent token get no `sub` (401). Parallel first requests of one person end with one principal (the loser repeats in a fresh scope and finds the winner; an invitation that lost the race to an auto-provision is merged into the principal and retired, not deleted). **Trust assumption:** the module binds an invitation to any issuer that the host's authentication accepts and that asserts a verified address, so a deployment accepts only identity providers whose address verification it trusts (one provider per deployment is the supported shape). `PrincipalCache` remembers the mapping for `Identity:PrincipalCacheDuration` (30 s) per instance; an answer read before a disable is not remembered after it (a version number). Built in step I-3: **the host side**. `HostOperator` (a person who runs the deployment, bound to no tenant; its token has **no tenant claim**), `HostRole`, `HostRoleGrant`, `HostRoleAssignment` (all `tenancy: none`), and the operations under `/api/v1/host/operators` and `/api/v1/host/roles` (host permissions `Identity.HostOperators.Manage`, `Identity.HostRoles.Manage`). `IdentityGrantStore` answers for a host principal from its host roles; the built-in **host administrator** role holds every host permission that the installed modules declare, computed at check time like the tenant administrator's, and the last active host administrator cannot be disabled or unassigned (checked in a serialisable transaction, tested on PostgreSQL and SQL Server). The sign-in transformation maps a token with no tenant claim to a host operator (unknown or disabled: no `sub`, 401). **`Identity:Bootstrap:HostOperators`** (`Issuer`, `Subject`, `DisplayName`) creates the first operators and the host administrator role at startup, only while no operator exists, and is safe when several instances start together (the `createsuperuser` of a new installation; it is allowed in Production). **`POST /api/v1/tenants/{tenantId}/administrators`** (host permission `Identity.TenantAdministrators.Invite`) is the one act of a host operator that writes tenant data: it invites the administrator of an existing tenant (404 otherwise), sets the tenant context for that one write and records an audit **action entry** of the tenant. Built in step I-4: **the hosts**. The `eolent-saas` template and the two samples use this module (the template's `ConfiguredStores.cs` and its `Administrators` and `HostOperators` settings are gone; see "Run it locally" in the template's AGENTS.md); `GET /api/v1/me/access` moved here from the tenants module (operation `identityMeAccessGet`). The samples run in the Development environment: the test token issuer is a pass-through `Identity:Issuers` entry and the fixture principals of the tenants are registered by `Identity:Seed` (`IdentitySeedSettings` of `Eolent.Kernel.Testing`); the sample with a host principal that switches tenants keeps that principal's grants in memory next to the module's store. The ZITADEL claims mapping is GL4a.

Rules of the build:

- **Exact match, additive, per tenant.** A user's permissions are the union of its roles' grants; the administrator role holds every tenant-scope permission the installed modules declare, **computed at check time** (no grant rows), and cannot be edited, renamed or deleted. A host-scope permission (`Tenants.Tenants.*`) can never be granted to a tenant role (400 `UnknownValue`). Only an `active` principal holds anything: an invited or disabled one holds nothing.
- **Grants take effect within the kernel's cache** (`AuthorizationOptions.CacheDuration`, 30 s by default, at most 60). A disabled user is locked out within 60 seconds at the latest (see the plan).
- **The last enabled administrator** cannot be unassigned or disabled (409 `Identity.Roles.LastAdministrator`). A role that is held cannot be deleted (409 `Identity.Roles.InUse`).
- **The first administrator of a tenant** appears after the tenant is created: the subscriber of `tenants.tenant.created` creates the administrator role and reads the address through `ITenantAdministratorHandover` (never from the event), invites it with the role and completes the hand-over. It sets the tenant context itself because the event has none.
- **Names**: role names are unique per tenant compared in lower case (`NormalizedName`); the name "Tenant administrator" is reserved for the built-in role. E-mail addresses are stored in lower case and are sensitive (redacted in the audit log; they never enter an event).
- **Settings** (section `Identity`): `AutoProvision` (off by default), `AutoProvisionLimitPerMinute`, `PrincipalCacheDuration` (0 to 60 s), `LastSeenInterval` (the time of the last sign-in is written at most that often, one hour), `Claims` (the names of the claims, standard ones and `tenant_id` by default), `Seed` (`Enabled`, `Principals[]` with `TenantId`, `PrincipalId`, `Email`, `Administrator`, `Permissions[]`) registers principals with grants at startup; `Issuers[]` names issuers whose token subject is the principal id and whose tokens pass the sign-in mapping as they are (tests and conformance runs; **every other issuer is mapped**). **A Production host refuses to start with either** (`IdentityStartup`). A host with this module registers no `IGrantStore` of its own (one registered after `AddEolent` wins).

## Layout

| Project | Holds | May use |
|---|---|---|
| `Eolent.Identity.Domain` | entities and their rules | the kernel |
| `Eolent.Identity.Contracts` | what other modules may use: lookups and events | nothing |
| `Eolent.Identity.Application` | use cases, validators, store interfaces | Domain, Contracts, the kernel |
| `Eolent.Identity.Infrastructure` | the EF Core model and stores | Application, Domain, Contracts |
| `Eolent.Identity.Api` | `module.json`, `IdentityModule`, endpoints | Application, Infrastructure, Contracts |
| `Eolent.Identity` | the package that references the layers | |

Architecture tests (`tests/Eolent.Architecture.Tests`) and the banned-API analyzer fail a build that breaks these rules. Another module is used through its `Contracts` project only, and only if `module.json` lists it under `dependencies` (ADR 0009).

## How to add things (do it in this order)

1. **A property of an entity**: Domain (the property), Infrastructure (`PrincipalModel`: type, length, index), Application (the validator and the DTOs), Api (the response record and the endpoint). Update the PRD requirement and the ERD first.
2. **A new entity**: run `eolent entity add <Entity> --module Identity --field name:string:required ...` (it writes the files of all layers, the registration, the endpoint mapping, the permissions and the manifest, and runs the tests; `--dry-run` shows the steps; `--json` for an agent), then `eolent migrations add`. Do it by hand only for what the command cannot do (references, rules, events). The entity name in `module.json` must match the class name; a tenant-scoped entity must implement `ITenantScoped`.
3. **An operation**: declare it once with `EolentOperation` in `PrincipalEndpoints`, add its permission to `module.json`, then run the module's tests with `EOLENT_UPDATE_MANIFESTS=1` (they rewrite `operations`), build, and run them again.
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

`dotnet test tests/Eolent.Identity.Tests`. Write the rules as tests of the use cases with the store replaced by a list in memory (see `PrincipalServiceTests`); add a test on a real database for anything the database enforces (unique indexes, constraints) in the data tests of the repository. Name each test after the PRD requirement it checks.

The store tests of the template run on the in-memory provider: they do not check how a query is translated or how the database compares text and ids. Text search (`Contains`) follows the database collation: on SQL Server it is usually case-insensitive and on PostgreSQL case-sensitive, so decide the rule you want and normalise in the store. The repository's data tests check the patterns the template uses (paging by sort value and id) on a real PostgreSQL and SQL Server (`KeysetPagingContract`); add a test there for any other query shape you introduce.

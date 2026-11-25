# Plan: the identity module (D14a)

Status: proposed 2026-11-25. Item D14a of the go-live plan (`GO-LIVE-PLAN.md` in the strategy repository, W1, decisions Q3 and Q10): persisted principals, roles and grants, the admin API, and sign-in through an **external** identity provider. It needs the tenants module first (`docs/plans/tenants-module.md`, D15).

## Why

The kernel already checks permissions (D9a) against an `IGrantStore` and reads the caller from the token claims `sub`, `tenant_id`, `principal_type` and `on_behalf_of`. Everything behind those two seams is a stand-in: `InMemoryGrantStore`, or grants read from configuration in the `eolent-saas` template. Nobody can create a role, grant a permission, invite a person or see who may do what in a running application. This is the largest single gap between Eolent and "log in, add users, give them rights" in a framework like Django.

## The decision this plan builds on

Q3 (David, 2026-11-25): **D14a with an external provider.** The embedded OpenIddict login (D14b, ADR 0005 option C) is not on the path to the Internal Alpha. Q10: the reference provider is ZITADEL, started from the compose file of item GL4a, run as a separate service; the module itself knows only standard OIDC/JWT and has no ZITADEL package dependency. A different provider (Keycloak, Entra ID) works if it can issue the claims below.

So the identity module does **not** store passwords, run a login page or issue tokens. The provider authenticates people; Eolent keeps who they are *inside Eolent* (a principal record), what they may do (roles and grants) and which tenant they belong to.

## What the module owns

| Concept | Entity | Scope |
|---|---|---|
| A person (later: an agent) of a tenant, known to Eolent | `Principal` | tenant-scoped |
| A host operator, known to Eolent | `HostOperator` | host-level (`tenancy: none`) |
| A named set of permissions of a tenant | `Role`, `RoleGrant` | tenant-scoped |
| Who holds which role in a tenant | `RoleAssignment` | tenant-scoped |
| A named set of host permissions | `HostRole`, `HostRoleGrant` | host-level (`tenancy: none`) |
| Who holds which host role | `HostRoleAssignment` | host-level |
| The pending invitation of a person | the `Principal` row with status `invited` | tenant-scoped |

Separate entities for host roles keep the tenant query filter simple (a tenant-scoped entity can never hold a host permission, because there is no column that could) and match the permission contract: host roles "exist outside every tenant".

### `Principal`

| Property | Rule |
|---|---|
| `Id` | UUIDv7, the **Eolent principal id**: it is the `sub` the kernel sees, the actor id in audit entries and events, and the key of grants. Immutable |
| `TenantId` | The tenant of a user (set by the data layer); the table is `tenancy: tenantScoped` for users. Host operators are rows of a second entity, `HostOperator`, `tenancy: none` (same reason as above) |
| `Kind` | `user` now; `agent` is reserved in the column and the grant store already works for it (agents are built by D24) |
| `Issuer`, `Subject` | The pair that the provider's token carries (`iss`, `sub`). Null while the principal is only `invited`. Unique together **through a filtered unique index `WHERE Subject IS NOT NULL`** (supported by PostgreSQL and SQL Server; a plain unique index would make a second invited principal collide on SQL Server, where NULLs compare equal in a unique index). The contract test inserts two invited principals on both databases |
| `Email` | Sensitive (redacted in the audit log). Unique per tenant, case-insensitive (stored lower case) |
| `DisplayName` | From the token `name` claim or entered at invitation. Not authoritative |
| `Status` | `invited`, `active`, `disabled` |
| `Source` | `invited` or `autoProvisioned` (see the first-request rule) |
| `LastSeenAt` | Updated at most once per hour per principal (a cheap write, not on every request) |

`HostOperator` has the same properties without `TenantId`/`Email` uniqueness per tenant (unique globally).

## How a token becomes a caller (the heart of the module)

The kernel reads `sub` as a UUID. The provider's `sub` is not one (ZITADEL: a number). A claims transformation (`IClaimsTransformation`, registered by `AddEolentIdentity()`, runs after the JWT is validated and before `UseEolentAuthenticationCheck`) turns the validated token into the claims the kernel expects:

1. Find the principal by `(iss, sub)`. If found and `active`: replace `sub` by the Eolent principal id (the original is kept as `idp_sub`) and continue.
2. If not found and the token carries the tenant claim: look for an `invited` principal in that tenant with the token's `email` when `email_verified` is `true`; if there is one, bind it (set `Issuer`, `Subject`, status `active`) and continue as in 1. A token whose email is not verified never binds an invitation.
3. If still not found and `Identity:AutoProvision` is on (default **off**; the sample and the stranger-test compose turn it on for development): create an `active` user with no roles in that tenant. It can sign in and see its own empty access, nothing more. Limit: at most `Identity:AutoProvisionLimitPerMinute` (default 60) new principals per tenant per minute, counted in memory per instance; beyond it the token is treated as unprovisioned (`401 Eolent.Unauthenticated`), a warning is logged and the limit is a test.
4. If the principal is `disabled`, the caller is unauthenticated (`401 Eolent.Unauthenticated`): the claims transformation produces no `sub`, so the kernel's existing "authenticated check" answers it.
5. A token with **no** tenant claim is a host principal candidate: look up `HostOperator` by `(iss, sub)`. Unknown: no `sub` (401). Known and `active`: `sub` is the host operator id and there is no tenant claim. Known but `disabled`: no `sub` (401), the same as step 4; a host operator disabled by another operator loses access within the cache bound below.

**What each sign-in path does in each state** (the tests are written from this table; a row with no state is a path that finds no principal):

| State of the principal found by `(iss, sub)` | Result |
|---|---|
| none, tenant claim present, an `invited` principal with the verified email exists | bind it (set issuer and subject, `active`), publish `identity.user.activated`, continue as `active` |
| none, tenant claim present, email absent or not verified, auto-provision off | no `sub`: `401` |
| none, tenant claim present, auto-provision on, under the limit | create `active` user with no roles, continue |
| none, tenant claim present, auto-provision on, over the limit | no `sub`: `401`, warning logged |
| none, no tenant claim, no host operator with `(iss, sub)` | no `sub`: `401` |
| `invited` (found by email, never by `(iss, sub)`) | only the binding row above can move it to `active` |
| `active` user | `sub` replaced by the Eolent id, continue |
| `disabled` user | no `sub`: `401` |
| `active` host operator, no tenant claim | `sub` replaced by the host operator id, continue |
| `disabled` host operator | no `sub`: `401` |
| `active` user but the tenant claim names another tenant than the principal's | no `sub`: `401` (a person never changes tenant through a token) |

**The tenant claim** (`tenant_id`, a UUID) is trusted: the provider must set it, and it must name an existing tenant. The compose file of GL4a maps an organisation of ZITADEL to a tenant by an action that adds the claim from organisation metadata; the identity module checks only that the tenant exists (the kernel does that as well, `Eolent.Unauthenticated` for a claim naming no tenant, `spec/tenancy.md` section 5). The claim names are options (`IdentityOptions.TenantClaim`, `SubjectClaim`, `EmailClaim`, `EmailVerifiedClaim`, `NameClaim`) so a provider that names them otherwise works; the defaults are the standard ones and `tenant_id`.

**Issuers whose `sub` already is the principal id** (the repository's test token issuer, `Eolent.Kernel.Testing`, and the hub's conformance tokens) are listed under `Identity:Issuers` with `SubjectIsPrincipalId: true`; for them the transformation does nothing, and the grants of those principals come from the grant store as before. Without this the conformance run of the sample host would need a registered principal per fixture token.

**Concurrent first requests.** A single-page app fires several calls at once, so the first requests of a person all miss the lookup and all try to create or bind the same `(iss, sub)`. On a unique-index conflict (`UniqueViolationException`) the transformation **re-reads the principal by `(iss, sub)` and uses it**, so exactly one row exists and every request proceeds as that principal; **Invitation before auto-provision, in one transaction**: step 2 (bind) always runs before step 3 (create) in the same transaction, so an invitation is never skipped. If an auto-provisioned principal for the same `(iss, sub)` nevertheless exists first (another request created it a moment earlier, or it was created before the invitation existed), the binder, after its unique violation and re-read, looks for an `invited` row of the tenant with the token's verified email; if there is one it **merges** it into the existing principal (copies its role assignments, sets the principal's `Source` to `invited`, deletes the invitation row, publishes `identity.user.activated`) in one transaction, so the roles of an invitation are never lost. `Principal` has a `Source` column (`invited` or `autoProvisioned`) for this and for the audit trail. The first activation publishes `identity.user.activated` once, from the request whose write committed.

Lookups are cached for 30 seconds per `(iss, sub)`, **per instance**. A change on this process drops the entry at once; **another instance keeps serving a disabled principal for up to 30 seconds**. That is the lock-out bound for disabling a user or a host operator: a disabled principal gets no `sub` (step 4), so the kernel's grant cache is never reached for that caller and adds nothing. The kernel's grant cache (30 seconds, `AuthorizationOptions.CacheDuration`) is what bounds a **role change**. Both are inside the 60 seconds of spec/permissions.md section 2. The module's `AGENTS.md` states the per-instance bound.

**What each sign-in path does in each state** (the tests are written from this table; a row with no state is a path that finds no principal):

| State of the principal found by `(iss, sub)` | Result |
|---|---|
| none, tenant claim present, an `invited` principal with the verified email exists | bind it (set issuer and subject, `active`), publish `identity.user.activated`, continue as `active` |
| none, tenant claim present, email absent or not verified, auto-provision off | no `sub`: `401` |
| none, tenant claim present, auto-provision on, under the limit | create `active` user with no roles, continue |
| none, tenant claim present, auto-provision on, over the limit | no `sub`: `401`, warning logged |
| none, no tenant claim, no host operator with `(iss, sub)` | no `sub`: `401` |
| `invited` (found by email, never by `(iss, sub)`) | only the binding row above can move it to `active` |
| `active` user | `sub` replaced by the Eolent id, continue |
| `disabled` user | no `sub`: `401` |
| `active` host operator, no tenant claim | `sub` replaced by the host operator id, continue |
| `disabled` host operator | no `sub`: `401` |
| `active` user but the tenant claim names another tenant than the principal's | no `sub`: `401` (a person never changes tenant through a token) |

**The tenant claim** (`tenant_id`, a UUID) is trusted: the provider must set it, and it must name an existing tenant. The compose file of GL4a maps an organisation of ZITADEL to a tenant by an action that adds the claim from organisation metadata; the identity module checks only that the tenant exists (the kernel does that as well, `Eolent.Unauthenticated` for a claim naming no tenant, `spec/tenancy.md` section 5). The claim names are options (`IdentityOptions.TenantClaim`, `SubjectClaim`, `EmailClaim`, `EmailVerifiedClaim`, `NameClaim`) so a provider that names them otherwise works; the defaults are the standard ones and `tenant_id`.

**Issuers whose `sub` already is the principal id** (the repository's test token issuer, `Eolent.Kernel.Testing`, and the hub's conformance tokens) are listed under `Identity:Issuers` with `SubjectIsPrincipalId: true`; for them the transformation does nothing, and the grants of those principals come from the grant store as before. Without this the conformance run of the sample host would need a registered principal per fixture token.

**Concurrent first requests.** A single-page app fires several calls at once, so the first requests of a person all miss the lookup and all try to create or bind the same `(iss, sub)`. On a unique-index conflict (`UniqueViolationException`) the transformation **re-reads the principal by `(iss, sub)` and uses it**, so exactly one row exists and every request proceeds as that principal; the same rule covers a race between an invitation binding and an auto-provision of the same person (the binding transaction wins by the unique index, the loser re-reads). The first activation publishes `identity.user.activated` once, from the request whose write committed.

Lookups are cached for 30 seconds per `(iss, sub)`, **per instance**. A change on this process drops the entry at once; **another instance keeps a disabled principal for up to 30 seconds**, and the kernel then caches grants for up to 30 more (`AuthorizationOptions.CacheDuration`), so a disabled user is locked out everywhere within 60 seconds at the latest, which is the bound the permission contract gives for grant changes (spec/permissions.md section 2). The module's `AGENTS.md` states the per-instance bound.

## Grants

`IdentityGrantStore : IGrantStore` answers `GetGrantsAsync(principalId, tenantId)`:

- For a tenant principal: the union of the grants of its roles in the tenant, plus `IsTenantAdministrator` when it holds the built-in administrator role. The kernel's checker turns that flag into "every tenant-scope permission that the installed modules declare" at check time (spec/permissions.md section 2), so a permission added by an upgrade reaches administrators with no grant row.
- For a host operator (`tenantId` null): the union of the grants of its host roles. A host operator that has acted within a tenant (switched) is a tenant check of the kernel, which already handles it.
- The kernel caches the result for 30 seconds; nothing here adds a second cache.

Rules enforced when grants are written (these are the module's validation, each a test):

- A permission must be declared by an installed module; otherwise `400 Eolent.Validation` with `Eolent.Validation.UnknownValue` on `/permission`.
- A permission of scope `host` cannot be put into a tenant role (`UnknownValue`, spec/permissions.md section 2). A permission of scope `tenant` cannot be put into a host role.
- A group grant in the interface is expanded by the **client** into one grant per permission; the API takes the single permissions. The API also offers `POST /api/v1/roles/{roleId}/grants` with a list, so one request grants a group (atomic).
- The built-in tenant administrator role: a system role created for each tenant (on the event `tenants.tenant.created`, and for tenants that exist when the module is first installed, by an idempotent step at startup); its grants cannot be edited, it cannot be deleted or renamed, it is assigned to users only (never to an agent), and **the last administrator cannot be removed or disabled** (`409 Identity.Roles.LastAdministrator`).
- A role name is unique within the tenant (case-insensitive); `409 Identity.Roles.NameTaken`.

## Operations

All tenant-scoped unless marked. Permissions are declared by this module, tenant scope (the host ones are marked).

| Operation | Path | Permission |
|---|---|---|
| `identityMeAccessGet` | `GET /api/v1/me/access` | authenticated only (takes over `MapEolentAccess`; response unchanged) |
| `identityUsersList`, `Get` | `GET /api/v1/users`, `/{userId}` | `Identity.Users.Read` (list: paging, `q` on email and name, `filter[status]`) |
| `identityUsersInvite` | `POST /api/v1/users` | `Identity.Users.Invite` (body: `email`, `displayName?`, `roleIds?`; `Idempotent`; `409 Identity.Users.EmailTaken`) |
| `identityUsersUpdate` | `PATCH /api/v1/users/{userId}` | `Identity.Users.Update` (`displayName`; `If-Match`) |
| `identityUsersDisable`, `Enable` | `POST /api/v1/users/{userId}/actions/disable`, `/enable` | `Identity.Users.Disable` |
| `identityRolesList`, `Get`, `Create`, `Update`, `Delete` | `/api/v1/roles` | `Identity.Roles.Read`, `.Create`, `.Update`, `.Delete` |
| `identityRoleGrantsList`, `Add`, `Remove` | `/api/v1/roles/{roleId}/grants` | `Identity.Roles.Read`, `Identity.Roles.Grant` |
| `identityRoleAssignmentsList`, `Add`, `Remove` | `/api/v1/users/{userId}/roles` | `Identity.Users.Read`, `Identity.Users.AssignRoles` |
| `identityPermissionsList` | `GET /api/v1/permissions` | `Identity.Roles.Read` (the catalogue the role editor needs: every declared permission of tenant scope with its parent and display name; read from the manifests, no entity) |
| `identityHostOperatorsList`, `Get`, `Create`, `Disable`, `Enable` | `/api/v1/host/operators` | **host** `Identity.HostOperators.Manage` (tenancy `none`) |
| `identityHostRolesList`, `Create`, `Update`, `Delete`, grants, assignments | `/api/v1/host/roles` | **host** `Identity.HostRoles.Manage` |
| `identityTenantAdministratorInvite` | `POST /api/v1/tenants/{tenantId}/administrators` | **host** `Identity.TenantAdministrators.Invite` (tenancy `none`). **The one explicit exception to "a host principal never writes tenant data"**, so a host operator can recover a tenant that has no administrator (the create request had none, or the address was wrong) without holding any tenant permission and without switching tenants |

Delete of a role that is assigned is refused (`409 Identity.Roles.InUse`); deleting a user is not offered (disable it; erasure of a person is a Parties/privacy concern, not built here, question 4).

A host principal is a caller with no tenant, so it needs no `Tenants.Tenants.Switch` for the `/host/*` operations. The conformance rules about host principals stay true: they never pass a tenant permission. **The exception above is narrow and guarded:** it checks only its own host permission; it sets the tenant context explicitly from the path for exactly one write (an invitation with the administrator role, never a role assignment of another kind, never an existing principal); it requires an active or suspended tenant that exists (`404` otherwise); it is written to the audit log as an **action entry** naming the tenant, the actor and the address' hash (not the address; `IAuditTrail`, D10f) and publishes `identity.user.invited` with the tenant id; and its tests cover: allowed with the permission, `403` without it, `404` for an unknown tenant, the audit entry, the event, and that the same host operator still gets `403 Eolent.Forbidden` on every tenant-scoped operation.

## Events

`identity.user.invited`, `identity.user.activated` (first sign-in), `identity.user.disabled`, `identity.user.enabled`, `identity.role.created`, `identity.role.deleted`, `identity.role.grants-changed`, `identity.role.assigned`, `identity.role.unassigned`. The data of the events **this module publishes** carries ids and role names, never an email (the manifest marks `Email` sensitive and the platform refuses it). The one email that reaches the module without a request is the first administrator's: it does **not** travel in an event. The module **subscribes** to `tenants.tenant.created` (a Contracts type of the tenants module, ADR 0009) and creates the administrator role of that tenant; when the event says `hasAdministrator`, it reads the address through `ITenantAdministratorHandover` of the tenants Contracts (tenants plan, question 5), creates the invitation with the administrator role, and calls `CompleteAsync` so the tenants module deletes its pending row. The address is published nowhere. The handler is idempotent (a redelivery changes nothing) and sets the tenant context from the event data, because the tenants entity is `tenancy: none`.

## Bootstrapping a new installation (`createsuperuser`)

A new installation has no host operator, so nobody can invite anybody. The step is **idempotent under concurrent start**: each configured operator is inserted if its `(Issuer, Subject)` is absent, a unique-index conflict (`UniqueViolationException`) counts as success, and the host administrator role is ensured the same way, so several instances starting at once end with one of each and no failed start. It runs only while the `HostOperator` table is empty at the start of the step, so an operator removed on purpose does not come back at the next restart. `Identity:Bootstrap:HostOperators` is a list of `{ issuer, subject, displayName }` (the identifiers the provider will send for the first operator). At startup, when the `HostOperator` table is empty, the module creates them and a built-in **host administrator** system role that holds every host permission that the installed modules declare (computed at check time like the tenant administrator, not stored; undeletable, the last holder cannot be removed). The compose file of GL4a prepares one operator and prints its `sub`. The CLI later gets `eolent identity create-host-operator` (not in this plan).

## Security notes

- The module never sees or stores a password or a provider secret; there is no endpoint that logs in.
- Tokens are validated by the host's JWT bearer setup (authority, audience, signature, expiry) before the module sees them; the module trusts only `iss`, `sub`, `email` (when `email_verified`), `name` and the tenant claim from a **validated** token.
- Binding an invitation needs a verified email: an attacker who controls an unverified email at the provider cannot take over an invitation.
- Auto-provisioning is off by default; with it on a stranger with a valid token of the right tenant gets a user without any role.
- A disabled user or host operator is locked out within **30 seconds** (the principal lookup cache of another instance; the process that made the change drops its own entry at once). A role change takes effect within the kernel's 30-second grant cache. Both are inside the 60 seconds of spec/permissions.md section 2.
- All changes are audited (entities `Principal`, `Role`, `RoleGrant`, `RoleAssignment`, host ones are `auditing: true`), so "who granted what" is in the audit log.

## Layers and files

`src/Eolent.Identity/` with `.Domain` (`Principal`, `Role`, `RoleGrant`, `RoleAssignment`, `HostOperator`, `HostRole`, `HostRoleGrant`, `HostRoleAssignment`, the rules about the administrator role), `.Contracts` (`IPrincipalLookup` for modules that need a user's display name by id, the event types), `.Application` (`PrincipalService`, `RoleService`, `HostService`, stores, validators, `IdentityOptions`, `PrincipalResolver` that the claims transformation calls), `.Infrastructure` (the model, EF stores, `IdentityGrantStore`), `.Api` (`IdentityModule`, endpoints, `IdentityClaimsTransformation`, `module.json`, `i18n`, event schemas), package `Eolent.Identity`. Tests in `tests/Eolent.Identity.Tests`. The module depends on `tenants` (manifest `dependencies`, Contracts only).

## Order of work (one pull request each, merged on green before the next)

1. **I-1 Principals, roles and grants** (needs D15 merged): the tenant-scoped entities `Principal` (created by invitation, with disable and enable), `Role`, `RoleGrant`, `RoleAssignment`, the built-in administrator role, `IdentityGrantStore`, the operations for users (list, get, invite, update, disable, enable), roles, grants, assignments and the permission catalogue, `me/access`, the subscriber of `tenants.tenant.created`, and the options `Identity:Issuers` with `SubjectIsPrincipalId` (issuers whose `sub` is already the principal id: the test token issuer and the hub's conformance tokens). Assignments to a principal that is not registered are refused (`UnknownValue`) always: there is no test mode. For samples and tests, `Identity:Seed` (a list of `{ tenantId, principalId, email, roles }`) registers principals and their roles at startup; it is honoured only when `Identity:Seed:Enabled` is true, and **the host refuses to start with it enabled in the Production environment**. The sample hosts switch to `IdentityGrantStore` in this step, with their fixture principals in `Identity:Seed`, so the hub's conformance run passes with real grants.
2. **I-2 Sign-in binding**: the claims transformation for providers whose `sub` is not a UUID, binding an invitation by verified email, optional auto-provisioning with its limit, disabled principals refused, the first-administrator invitation from the event arriving as a real person, the lookup cache.
3. **I-3 Host side**: `HostOperator`, host roles and assignments, the bootstrap, the `/host/*` operations and the guarded tenant-administrator invitation.
4. **I-4 Templates and the reference provider**: the `eolent-saas` template wired to the module (JWT options for the reference provider documented, `AutoProvision` for development), the template CI jobs green, the ZITADEL claims mapping handed to GL4a, a conformance run where tenant A and B users are signed-in principals of the reference provider.

## Tests that prove it

- Grants: exact match, union of roles, administrator set computed at check time (a permission added by a module that is installed later reaches an administrator and not an ordinary role), a host permission refused in a tenant role, a tenant permission refused in a host role, permissions of tenant A not applying in tenant B, removing a grant effective within the cache duration (a test with a short duration), unknown permission refused, group grant atomic.
- Administrator rules: cannot edit or delete the system role, cannot assign it to an agent principal, last administrator cannot be removed, disabled or demoted.
- Cited contracts: the plan's references to the hub contracts (`spec/tenancy.md` sections 1, 2 and 5, `spec/permissions.md` sections 2, 5 and 6) were read against the files of the hub on 2026-11-25; a test of the manifests checks the permission scopes the plan relies on.
- The claims transformation, as unit tests on a table of cases: known principal, an unknown principal with auto-provisioning off, with it on, an invitation bound by a verified email, an unverified email that must not bind, a disabled principal (401), a disabled host operator (401), two parallel first requests of one person (one row, both succeed, one event), an invitation binding racing an auto-provision (the auto-provision commits first: the invitation's roles end up on the principal and the invitation row is gone), no tenant claim and a known host operator, no tenant claim and an unknown subject, a tenant claim naming no tenant, `SubjectIsPrincipalId` pass-through, custom claim names.
- HTTP end to end with the test token issuer and the real stores on the in-memory provider, plus the database contracts on PostgreSQL and SQL Server for the unique indexes (`(Issuer, Subject)` filtered, two invited principals together, email per tenant, role name per tenant, one assignment per principal and role).
- The manifests are valid, operations equal the code, the OpenAPI description passes the hub's checks, architecture tests pass with no exception.
- The hub's conformance suite against the sample host, with real registered principals (I-4).

## Open questions (each says what the build does meanwhile)

| # | Question | What the build does meanwhile |
|---|---|---|
| 1 | Auto-provisioning default | Off; the development compose turns it on |
| 2 | An invitation binds by verified email only; the provider must mark emails verified (ZITADEL does when its email check is done) | As stated |
| 3 | Host operators: should a host operator be a tenant-less principal registered in Eolent, or may the provider mark them by a claim (for example an organisation) and need no row? | A row (explicit, auditable) |
| 4 | Erasure of a person (disable only here) | Disable only; the link to the Parties erasure design is later |
| 5 | `agent` principals and their explicit grants (D24) | The column and the grant store work for them; no API in this plan |
| 6 | Two-factor, password policy and sessions belong to the provider (the hub example manifest has `Identity.TwoFactor` and `Identity.Password.MinimumLength`) | Not declared by this module; the hub example is for the embedded login (D14b). The module's manifest is a different file; the hub example stays as the D14b illustration, and a note is added to it in a small hub pull request |
| 7 | Should the identity module serve the provider's user list (sync) instead of just-in-time creation? | Just-in-time and invitation only |
| 8 | The first administrator appears eventually after tenant creation (see the tenants plan, question 6) | As there |
| 9 | An invitation and an auto-provision of the same person racing: the invitation is tried first and merged into an auto-provisioned principal, never dropped | As the first-request rule says |

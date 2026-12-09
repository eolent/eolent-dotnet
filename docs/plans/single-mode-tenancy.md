# Plan: single-mode tenancy (ADR 0017)

Status: accepted 2026-12-07; S1 (the kernel) done (#230), S2 (identity) done (#235), S3 (the template) done (#236), S4 (conformance in single and multi) done (#238), S5 (single to multi) done (#254); the plan is complete; the template step keeps the reference provider's claim target for a single host and sets the built-in tenant to the id it puts into its tokens (`host-env.sh --single`), since a single host accepts tokens with or without the claim; the MCP tool `new_application` gets its `tenancy` input (hub eolent/eolent#115) in S4, which moves the hub pin, and makes a multi application until then; the maintainer decided the four questions at the end, each as recommended. It implements the deployment modes of hub [ADR 0017](https://github.com/eolent/eolent/blob/main/docs/adr/0017-single-and-multi-tenant-deployments.md) and section 2a of the hub's `spec/tenancy.md` in this repository. Bound-tenant entities (ADR 0017, section 2) and imported entities (ADR 0018) are a separate plan; this one only leaves the bound tenant a place to fall back to (the built-in tenant).

## Why

Most applications built on Eolent hold one company's data. Today every one of them pays for multi-tenancy:

- every access token must carry a `tenant_id` claim, so the identity provider needs a claim mapping (in `deploy/reference-idp/`), and the id in it must equal the tenant the application created;
- there are two kinds of callers. Host operators have their own roles, permissions, bootstrap (`Identity:Bootstrap:HostOperators`) and screens, and the tenants module is installed even though there will never be a second tenant;
- the fixed tenant (`TenancyOptions.FixedTenantId`) removes `Eolent.TenantRequired` for host principals and nothing else.

A `single` deployment has one built-in tenant, no tenant resolution and no host principals. A token without `tenant_id` belongs to the built-in tenant's users. The data layer is unchanged: tenant-scoped tables keep their tenant column, filled with the built-in tenant, so the same module code and schema serve both modes. The deployment can later become `multi`.

## What the code does today

- **Resolution.** `TenantResolver` (`src/Eolent.Kernel/Tenants/TenantResolver.cs`) resolves the tenant from the token claim, the `X-Eolent-Tenant` header, the host name and the fixed tenant. `TenantResolutionMiddleware` reads the claim, builds `TenantSignals` and treats an authenticated caller without a `tenant_id` claim as a host principal (`TenantSignals.IsHostPrincipal`).
- **Callers.** `ClaimsCaller.From` (`src/Eolent.Kernel.AspNetCore/Authorization.cs`) makes the same decision for the permission checks: no `tenant_id` means `PrincipalKind.Host`.
- **Options.** `TenancyOptions` (`src/Eolent.Kernel/Tenants/TenantDirectory.cs`) has `BaseDomain`, `ReservedLabels` and `FixedTenantId`. `AddEolentTenancy()` takes an `Action<TenancyOptions>` and does not bind configuration.
- **Directory.** The tenants module supplies `ITenantDirectory` over its table.
- **Identity and the tenants module.** Identity depends on the tenants module through `Eolent.Tenants.Contracts`:
  - `TenantCreatedSubscriber` creates a new tenant's administrator role and invites its first administrator;
  - `HostService` uses `ITenantLookup`;
  - `IdentitySignInTransformation` refuses a token whose tenant is not in the directory and resolves host operators for tokens without a tenant claim.
- **Host-only operations.** These are mapped by the tenants module (`TenantEndpoints`, six operations) and by identity (`HostEndpoints`, the host operators and host roles).
- **The access endpoint.** `GET /api/v1/me/access` returns `tenantId`, `tenantName`, `permissions` and `features`, but not yet `tenancy`.
- **The template.** `templates/eolent-saas` installs the tenants module, `Tenants:Bootstrap` and, with `--auth oidc`, `Identity:Bootstrap:HostOperators`. With `--auth own`, own tokens carry `tenant_id` for tenant principals.

## Design

### 1. Mode and built-in tenant (kernel)

- `TenancyOptions` gains three properties:
  - `Mode`, `Single` or `Multi`;
  - `BuiltInTenantId`, a `Guid?`: `null` in `Multi`; in `Single` it must be set and must not be the nil UUID (a configuration value that is empty or not a UUID is an error that names the key, never a silent nil tenant);
  - `BuiltInTenantName`, an optional display name, returned as `tenantName`.
- `AddEolentTenancy(IConfiguration)` binds the section `Eolent:Tenancy`. The existing overload stays.
- The kernel's default is `Multi`, so an existing host that does not configure a mode keeps working unchanged (question 2). The template sets `Single` for new applications (section 4).
- **Start-up checks.** Each is a clear error at start-up, so a misconfigured deployment never serves requests:
  - `Single` requires a non-empty `BuiltInTenantId`, and refuses `FixedTenantId`, `BaseDomain` and the tenants module;
  - `Multi` refuses `BuiltInTenantId`.
- **Directory.** In `Single`, the kernel registers `BuiltInTenantDirectory`, an `ITenantDirectory` that knows exactly one tenant: the built-in one, always `Active`, with its configured name and the slug `default` (`TenancyOptions.BuiltInTenantSlug`; it never selects the tenant, because a single deployment does not resolve host names). There is no table and no tenants module. The tenant cannot be suspended (hub `spec/tenancy.md` section 2a).

### 2. Resolution and callers (kernel)

A `single` deployment has no host principals. The decision "no `tenant_id` means host principal" is made today in three places, and each of them now reads the mode:

- **`TenantSignals`** gets the mode. In `Single`:
  - an authenticated caller is a tenant principal of the built-in tenant whether or not its token has `tenant_id`;
  - a `tenant_id` naming any other tenant, or one that is not a UUID, is `401 Eolent.Unauthenticated`;
  - `IsHostPrincipal` is always false.
- **`TenantResolver`** gets a `Single` branch: no header check, no host-name lookup, no fixed tenant. The tenant is the built-in one for every `tenantScoped` operation. `X-Eolent-Tenant` is ignored whatever its value, including a value that is not a UUID. `Eolent.TenantRequired`, `TenantNotFound`, `TenantMismatch` and `TenantSuspended` cannot occur.
- **`ClaimsCaller.From`** takes the mode. In `Single`, a user token without `tenant_id` becomes `PrincipalKind.User` in the built-in tenant, never `PrincipalKind.Host`, and a token whose `tenant_id` names another tenant has no caller (`401`). An agent token (`principal_type` `agent`) without `tenant_id` becomes an agent of the built-in tenant. It still needs `on_behalf_of`, exactly as in `Multi`: an agent token without it has no caller (`401`).
- **Code without a request.** Background jobs, event handlers and migrations set the built-in tenant themselves. The kernel offers `ITenancyMode` (`Mode`, `BuiltInTenantId`) so they need not read options. Today they set the tenant from event data, and that keeps working because events carry the built-in tenant.
- **Not in a claims transformation.** ASP.NET Core resolves a single `IClaimsTransformation`, and identity already uses it (`IdentitySignInTransformation`). Adding a `tenant_id` claim there would make the claim depend on whether identity is installed. Reading the mode in the three places above works for hosts with and without identity (`--auth own`).

### 3. Identity without the tenants module

- **No host operators.** In `Single`, none of identity's `HostEndpoints` is served (the generic rule below).
  - `Identity:Bootstrap:HostOperators` is refused at start-up.
  - The sign-in transformation never takes the host-operator path, because a token without `tenant_id` belongs to the built-in tenant's users.
  - The `PermissionTenantSwitchPolicy` and `Tenants.Tenants.Switch` are not registered.
- **The built-in tenant's administrator role.** It is ensured at start-up (the same idempotent `EnsureAdministratorRoleAsync` that `TenantCreatedSubscriber` calls in `Multi`), because no `tenants.tenant.created` event will ever come.
- **The first administrator.** A new setting, `Identity:Bootstrap:TenantAdministrators` (a list of e-mail addresses), invites the first administrators of the built-in tenant at start-up. They are exempt from the grantor rule, as hub ADR 0011 and `spec/permissions.md` exempt the first administrator of a tenant a host operator creates. This replaces the host operator's job of creating the tenant with an administrator. It is idempotent, and an address already invited is left alone.
- **Dependencies.** `Eolent.Tenants.Contracts` stays a dependency, because it holds only contracts. The manifest dependency on `tenants` becomes optional (hub ADR 0023, added while building S2): with only required dependencies, the kernel refused identity without the tenants module. `HostService` and `TenantCreatedSubscriber` take the tenants services as optional. They stay registered, because the outbox dispatcher builds every subscriber for every event.
- **Host-only operations disappear in `Single`, generically.** The kernel treats an operation as host-only when its `x-eolent-tenancy` is `none` and the permission it requires is a host permission (hub `spec/tenancy.md` section 3). In a `Single` deployment such an operation is not served (`404 Eolent.NotFound`, answered by the tenancy middleware before anything else of the operation runs). This holds for every caller that reaches the tenancy middleware: a tenant principal gets `404`, not `403`, so it learns nothing about operations that do not exist in this deployment. A request without a valid token never reaches that answer: it gets `401` from the authentication check, which runs before the tenancy middleware, as for every other operation that needs a caller and is left out of the OpenAPI description. The endpoints stay mapped, so the manifest check still matches each module's `operations`, and no module, add-on modules included, needs to change. The only operations left out are those no caller of a `Single` deployment could pass anyway, because nobody holds a host permission there.

### 4. The application template

- **Rename.** `eolent-saas` is renamed `eolent-app`, because it is no longer a SaaS-only starting point (ADR 0017, decision 1). `eolent-saas` stays for one release as a second short name that prints a notice (question 1). The alias keeps today's behaviour: it creates a `multi` application unless `--tenancy single` is given, so nobody who asks for the SaaS starting point by its old name gets a single-mode application without asking. Only `eolent-app` defaults to `single`.
- **A new parameter, `--tenancy single|multi`, default `single`.**
  - `single` installs no tenants module. It writes `Eolent:Tenancy:Mode=Single` and a `BuiltInTenantId` generated when the application is created (a fresh UUID, never the nil UUID), and replaces `Tenants:Bootstrap` and `Identity:Bootstrap:HostOperators` with `Identity:Bootstrap:TenantAdministrators`.
  - `multi` is today's template.
- **Sign-in.** With `--auth own`, own tokens are issued without `tenant_id` in `single`. With `--auth oidc`, the reference identity provider (`deploy/reference-idp/`) needs no `tenant_id` claim mapping in `single`, and its setup script skips that step.
- **Documentation.** The template's `AGENTS.md`, `DEPLOYMENT.md`, the getting-started guide and the tutorial describe `single` first and `multi` as the option for a SaaS product. The CLI (`eolent new`) and the MCP tool that creates an application pass `--tenancy` through.

### 5. The access endpoint

`GET /api/v1/me/access` gains `tenancy`, `single` or `multi`, as hub `spec/permissions.md` section 4 requires. The web kit (eolent-react) reads it to hide the tenant picker and the host screens. That kit change is a follow-up in eolent-react; the kit must tolerate a missing `tenancy` until this lands.

### 6. From single to multi

The start-up checks of section 1 refuse the tenants module in `Single`, so there is no intermediate state in which a running `Single` host has the module. The switch is one change of configuration and one restart:

1. Before the switch, add the `tenant_id` claim mapping at the identity provider for the built-in tenant's users (see "Identity providers" below).
2. Stop the application.
3. In one change: install the tenants module, set `Mode=Multi`, remove `BuiltInTenantId` and `Identity:Bootstrap:TenantAdministrators` (it belongs to a `Single` deployment, and S2 refuses it in `Multi`), and give the tenants module's first-tenant bootstrap (`Tenants:Bootstrap`) the built-in tenant's id, slug and name. S5 adds an `Id` to that bootstrap if it does not take one yet.
4. Generate and apply the migration that creates the tenants module's tables.
5. Start the application. The bootstrap inserts the built-in tenant as an ordinary tenant with the same id, and is given no first administrator. Identity's subscriber of `tenants.tenant.created` therefore only ensures the administrator role, which is already there (idempotent), and invites nobody. The people `Identity:Bootstrap:TenantAdministrators` invited in `Single` keep their principals and roles, and pending invitations stay as they are. The switch sends no second invitation.
6. Register host operators (`Identity:Bootstrap:HostOperators`).

The tenant-scoped data needs no migration, because it already carries the built-in tenant's id.

- **Identity providers.** Tokens without `tenant_id` are host tokens again after the switch. The procedure therefore tells the operator to add the claim mapping at the identity provider before the switch, and the documentation says so prominently.
- **Test.** An integration test creates data in `single`, switches and reads the same data in `multi`.
- **The other direction.** Multi to single is not supported (ADR 0017).

### 7. The fixed tenant

`FixedTenantId` is deprecated: an `[Obsolete]` attribute that points to `Mode=Single`, plus a note in the changelog. It is removed when eolent-kotlin also supports `single`, as the hub contract says. Nothing else changes for hosts that use it today.

## Conformance

The hub's conformance suite has the single-mode category (eolent/eolent#105). `build/hub-ref.txt` moves to a hub commit that has it. `build/check-tutorial.sh` then runs the suite against a generated application in each mode:

- a `single` application with the fixtures `deployment.tenancy: single`, and tokens without `tenant_id` and with another tenant's `tenant_id` (`noTenantClaim`, `otherTenantClaim`);
- a `multi` application as today.

Both runs have `EOLENT_REQUIRE_ALL_PRINCIPALS=1`, so a missing token is a failure, not a skip.

## Pull requests

Each is a separate PR that cites this plan, in this order:

| # | Content | Done when |
|---|---|---|
| S1 | Kernel: options and configuration binding, start-up checks, `BuiltInTenantDirectory`, the `Single` branch of `TenantSignals`, `TenantResolver` and `ClaimsCaller`, `ITenancyMode`, `tenancy` in `/me/access`, and host-only operations neither served nor described in `Single`. `FixedTenantId` marked obsolete | unit tests for every rule of hub `spec/tenancy.md` section 2a; existing tests unchanged in `Multi` |
| S2 | Identity in `Single`: no host bootstrap, the built-in administrator role and `Identity:Bootstrap:TenantAdministrators` with the grantor exemption, sign-in without the operator path | integration tests with a `Single` host with identity and without the tenants module |
| S3 | Template `eolent-app` with `--tenancy` (default `single`), the `eolent-saas` alias (default `multi`), `--auth own` and `--auth oidc` in single, reference IdP setup without the claim mapping, CLI and MCP pass-through, documentation | generated applications build and start in every combination (`single`/`multi` × `oidc`/`own`) in `build/check-templates-external.sh`; the conformance runs are S4, in `build/check-tutorial.sh` |
| S4 | `build/hub-ref.txt` to a hub commit with the single-mode category; the tutorial check runs the suite in `single` and in `multi` | CI green with both runs and `EOLENT_REQUIRE_ALL_PRINCIPALS=1` |
| S5 | From single to multi: the tenants module's bootstrap with the built-in tenant's id, the procedure of section 6 in `DEPLOYMENT.md`, the integration test | the test reads in `multi` the data written in `single` |

Follow-ups outside this repository: the web kit reads `tenancy` (eolent-react); eolent-kotlin implements the same; the hub removes the fixed tenant once both have.

## Questions

Decided by the maintainer on 2026-12-07, each as recommended.

1. (Decided as recommended.) **Template name.** Rename `eolent-saas` to `eolent-app` and keep `eolent-saas` as a second short name for one release? Recommendation: yes. A clean rename breaks the commands in existing guides and agent sessions without warning.
2. (Decided as recommended.) **Kernel default.** When a host configures no mode, is it `Multi` (no change for existing hosts) or `Single` (what ADR 0017 calls the default)? Recommendation: `Multi` in the kernel, `Single` in the template. ADR 0017 makes `single` the default for a *new application*, which the template decides, and a silent change of mode in an upgraded host would turn its host operators into tenant users.
3. (Decided as recommended.) **The first administrator in single.** A new setting `Identity:Bootstrap:TenantAdministrators` (invite by e-mail address at start-up), or reuse the host operator bootstrap and turn host operators into tenant administrators? Recommendation: the new setting. ADR 0017 says host operators and ordinary users never mix, and reusing the operator setting would blur that.
4. (Decided as recommended.) **Own tokens.** With `--auth own` in `single`, are tokens issued without `tenant_id`? Recommendation: yes. The claim carries nothing in `single`, and leaving it out is what makes a switch to an external identity provider simple.

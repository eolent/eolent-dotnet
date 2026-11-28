# Plan: a host that issues its own tokens

Status: phase 1 built 2026-11-28 (`AddEolentOwnTokens`, the key check, `--mint-token`, #126); phase 2 as a guide and a checked recipe (`build/check-own-tokens.sh`); the `--auth own` template option and the deployment kit without identity-provider variables are not built; phase 3 is eolent-react#79. Answers [#116](https://github.com/eolent/eolent-dotnet/issues/116) (findings of an agent that built the RealWorld application on Eolent: the host's authentication, a development token, the conformance fixtures' second tenant and the deployment kit). A change to `Eolent.Kernel.AspNetCore`, the `eolent-saas` template and the CLI. The web side (a password-form session in the kit) is [eolent-react#79](https://github.com/eolent/eolent-react/issues/79) and not part of this plan.

## Problem

Everything the templates and kits know about signing in assumes an external identity provider. An application whose accounts live in its own tables (RealWorld: accounts, a password, a token the host signs itself, claims `sub` and `tenant_id`, no identity module) had to write, with no guidance, about 90 minutes of plumbing that every such application will write the same way:

1. **The authentication of the host** (F11): the template's `Program.cs` needs `Authentication:Authority` and `:Audience` at startup and wires `AddJwtBearer` for a provider. The agent rewrote it for an HS256 key of the host.
2. **The signing key's checks** (the plan of that build asked for exactly this): the kernel has none. The agent wrote its own: a host outside Development refuses a missing key, a key shorter than the hash (32 bytes for HS256) and the key that `appsettings.Development.json` publishes, naming the setting and never the value.
3. **A development token** (F16): tests, the conformance suite and a person at a terminal need a token for a given `sub` and tenant without signing in. The agent added `--mint-token sub=<uuid> [tenant=<uuid>|none]` to the host, Development only, no endpoint.
4. **A second tenant for the conformance suite** (F17): the suite's fixtures need tenant B with a principal. The tenants module can make it (`TenantProvisioner.EnsureAsync`, which the module's guide names for "samples and tests that need tenants with fixed ids"), but the agent did not find it and inserted rows with SQL. That is a documentation gap, not a missing feature.
5. **The deployment kit** (F25): `compose.yaml`, `.env.example` and the web image require `AUTHENTICATION_AUTHORITY`, `WEB_CLIENT_ID` and `WEB_SCOPE`; the web image refuses to build without them.

## Decision

Three phases, each its own pull request; the first two are this repository, the third is documented here and built in eolent-react.

### Phase 1: own tokens in `Eolent.Kernel.AspNetCore`

- `services.AddEolentOwnTokens(configuration, options => options.Issuer = "realworld")` registers the JWT bearer authentication for tokens of this host and `IOwnTokenIssuer`:
  - validation: HS256 only (`ValidAlgorithms`), the issuer and audience of the options (the audience defaults to the issuer), lifetime, a clock skew of one minute, the key from `Tokens:SigningKey` (the setting name is an option); the identity claim is `sub` and the tenant claim `tenant_id`, as the kernel reads them;
  - `IOwnTokenIssuer.Issue(Guid subject, Guid? tenant, TimeSpan? lifetime = null)` returns the signed token (the default lifetime is an option, one hour; a principal of the host has no tenant).
- **The key check** is part of it, not of the application: `AddEolentOwnTokens` adds a startup check that, outside Development, stops the host when `Tokens:SigningKey` is missing, shorter than 32 bytes, or starts with `development-only-` (the convention for the key in `appsettings.Development.json`: a key that the repository publishes must say so). The message names the setting and the rule, never the value. A test starts a host in Production with each case and expects the failure (the plan of that build asked for exactly this).
- **The development token**: `EolentDevelopmentTokens.TryRun(args, host)` handles `--mint-token sub=<uuid> [tenant=<uuid>|none]` for a host in Development, prints the token and returns the exit code; elsewhere it refuses (exit 2) and there is no endpoint. The host's `Program.cs` calls it once, before it runs.
- Not in the first version: asymmetric keys and key rotation (a list of keys for validation, one for signing, is the likely shape; an application that needs them uses an identity provider), refresh tokens and a login endpoint (accounts and passwords are the application's own: RealWorld's `POST /api/users/login` is application code).

### Phase 2: the template option and the guide

- `eolent new <Name> --auth own` (tool `new_application`, field `auth`: `oidc`, the default, or `own`). The generated host uses `AddEolentOwnTokens`, omits `Authentication:*` and the identity module, keeps the tenants module with `Tenants:Bootstrap:RequireAdministrator` false (#115), and calls `EolentDevelopmentTokens.TryRun`. `appsettings.Development.json` carries a `development-only-` key; `.env.example` and `compose.yaml` have `TOKENS__SIGNINGKEY` (required, no default) in place of the identity-provider variables; the web image takes its sign-in settings only when `--web` is combined with `oidc`.
- The guide of the template gets a section "A host that issues its own tokens": the pieces above, how a handler reads the caller, and the conformance fixtures: tenant B with `TenantProvisioner.EnsureAsync(id, slug, name, null, ct)` from a development-only command of the host (`--seed-conformance`, Development only, as the token helper), and the principals of the fixtures minted with `--mint-token`. The recipe replaces the SQL of F17.
- Tests: the generated application from `--auth own` builds, starts in Development, answers 401 without a token and 200 with a minted one; the architecture and manifest checks pass; the package check for the template stays.

### Phase 3: the web side (eolent-react)

A password-form `AuthSession` for the kit and a template switch for `--web` with `--auth own` (eolent-react#79, F18). Out of this repository.

## Open questions

1. **The name** of the setting and the API (`Tokens:SigningKey`, `AddEolentOwnTokens`): taken from what the RealWorld host did and shortened; say if the module naming wants another.
2. **HS256 only** in the first version: an application with several services that validate each other's tokens needs asymmetric keys, and then it has the identity-provider route. Say if that is too narrow.
3. **`--auth own` in the CLI** or a second template: the CLI option keeps one template; a second would diverge.

## Tests of phase 1

Unit tests with a `WebApplicationFactory`-free host (the kernel's existing pipeline tests): a token that `IOwnTokenIssuer` issued is accepted with its `sub` and `tenant_id`; a token with another key, another algorithm (`none`, HS384), another issuer or audience, an expired one and one without `sub` is a 401; the key check refuses each bad key outside Development and accepts a good one, and never prints the value; the development helper prints a token in Development and exits 2 elsewhere.

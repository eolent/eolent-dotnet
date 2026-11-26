# Plan: the reference identity provider (GL4a)

Status: proposed 2026-11-26. Item GL4a of the go-live plan (`GO-LIVE-PLAN.md` in the strategy repository, W1, decision Q10; ADR 0005 row in eolent/eolent#56). Builds on the identity module (D14a, merged in #65 to #68) and the tenants module (D15).

## Why

A developer who runs `eolent new` gets a host that validates tokens of an external provider, but nothing issues those tokens. Without a provider the first day ends at "now configure OIDC yourself". The go-live plan fixes ZITADEL as the **reference** setup: a compose file with a prepared organisation, users, roles and a client, and a mapping that gives every token the `tenant_id` claim the spec asks for (`spec/tenancy.md` section 2: an organisation is a tenant). The stranger test (GL9) runs against it.

ZITADEL is AGPL-3.0, so it is **a separate service of the reference setup and never a dependency of a package** (ADR 0005 row). Any OIDC/JWT provider can replace it; only the setup scripts change.

## Provenance (GL4b, done)

The check is recorded in `briefs/gl4b-zitadel-provenance-2026-11-26.md` of the strategy repository. In short: nothing in `ap-lightauth`'s ZITADEL setup is GT2-derived, but this plan copies **no file** from it. The scripts here are written afresh from the method (ZITADEL's own compose files fetched at a pinned release tag, an override for a bootstrap machine user, objects created through the management API) and use Eolent names. ZITADEL's own deployment files are fetched at start-up and are not vendored into this repository.

## What it is

A folder `deploy/reference-idp/` in this repository (not part of any package, not published to NuGet), with its own `README.md`:

| File | Purpose |
|---|---|
| `up.sh` | Starts ZITADEL, its PostgreSQL, login UI and proxy from ZITADEL's official compose files at the version in `ZITADEL_VERSION` (pinned, a file in the folder). `up.sh down` keeps the data, `up.sh reset` deletes it. Local secrets are generated on the first run into a git-ignored `.stack/` |
| `compose.override.yml` | Eolent's additions to the official file: a bootstrap machine user and its token path, and the claim target (below) as one more service |
| `bootstrap.sh` | Idempotent, through the management API: the project `eolent`, the roles it asserts into tokens, one web application (authorization code with PKCE, no secret, JWT access tokens), one machine user for service calls, the first organisation with its administrator and a test user |
| `add-tenant.sh <tenant-id> <name>` | Creates an organisation for an existing Eolent tenant, stores the tenant id as the organisation's metadata and creates a first user. This is the step of the stranger test "create a second tenant and a user in it" |
| `claims/` | The claim target (see below) with its tests |

Everything is **local use only**: fixed test passwords come from a generated `.env`, not from the repository, and the setup refuses to run when `ASPNETCORE_ENVIRONMENT=Production` is set in the shell.

## The `tenant_id` claim: the one risky part

ZITADEL's tokens carry the organisation of the user as `urn:zitadel:iam:user:resourceowner:id` (a number, not a UUID). The kernel wants `tenant_id`, the tenant's UUID. Three ways to get it, in order of preference:

| | How | Cost |
|---|---|---|
| **A. A ZITADEL action (v2) on `preaccesstoken`** (and `preuserinfo`) that adds the claim from the organisation's metadata `tenant_id` | A small HTTP target in the compose file: it receives the function call, reads the metadata, answers with `{"append_claims":[{"key":"tenant_id","value":"<uuid>"}]}`. The identity module and the kernel stay provider-neutral | One more tiny service; the action format of ZITADEL 4.x must be matched (the spike checks it) |
| B. The built-in metadata scope (`urn:zitadel:iam:user:metadata`) with the tenant id stored as **user** metadata | No extra service, but the claim is a base64-encoded value inside an object, so Eolent needs a provider-specific reader | Provider-specific code in the identity module |
| C. A table in Eolent mapping organisation ids to tenant ids | The identity module reads `urn:zitadel:iam:user:resourceowner:id` and looks the tenant up | Provider-specific code and a new entity |

**Recommendation: A**, because the spec's contract ("the token carries `tenant_id`") then holds for every token the setup issues, and B and C put ZITADEL knowledge into the product. The first step is a **spike that proves A on the pinned version**; if the action cannot add the claim to the access token in that version, the plan stops there and the question goes to David with B and C costed.

The claim target is a small program in the repository (a few dozen lines of ASP.NET Core minimal API, tested with the host test tooling, never published, built into an image by the compose file). It validates ZITADEL's request signature (the signing key is created by `bootstrap.sh`) and refuses anything unsigned, because an unsigned endpoint would let anyone mint a tenant id.

## How a host uses it

`eolent new` already produces `appsettings.json` with the `Identity` block (#68). The reference setup adds `appsettings.ReferenceIdp.json` to the template: the authority (`http://localhost:8080`), the audience (the project id), the claim names (`tenant_id` and the standard ones), and `Identity:AutoProvision` off. The sign-in rules of the identity module (binding by verified e-mail, invitations) are unchanged. `AGENTS.md` and the getting started text of the template say how to run `up.sh`, `bootstrap.sh` and `add-tenant.sh`.

## Steps (one pull request each, each merged before the next)

1. **Spike (PR with the findings in this file's "Findings" section):** run the pinned ZITADEL, prove that an action adds `tenant_id` to an access token for a user, a machine user and an id token, and record the exact request and response of the action target and what happens for a user whose organisation has no metadata (it must get **no** `tenant_id`, which the kernel refuses with 401).
2. **`deploy/reference-idp/` scripts and the claim target** with tests for the target; a CI job that starts the stack, runs `bootstrap.sh`, requests a token for the test user and asserts the claims `iss`, `aud`, `sub` and `tenant_id`.
3. **Template wiring and the end-to-end check:** a host generated from `eolent-saas` accepts that token, signs the person in through the identity module (the sign-in creates or binds the principal) and answers `GET /api/v1/me/access`; `add-tenant.sh` for a second tenant shows that the user of one tenant gets 403 on the other's data.
4. **Docs:** the template `AGENTS.md`, `deploy/reference-idp/README.md`, and the `known gotchas` list (token type, scopes).

## What this does not do

- It does not create ZITADEL organisations automatically when a tenant is created in Eolent (`add-tenant.sh` does it by hand). A provider-neutral hook (an event of the tenants module consumed by a provisioning adapter) is a later item if pilots need it.
- It does not run ZITADEL in production; the deployment kit (GL4) documents what a production identity provider needs.
- It does not add a login page or password handling to Eolent (Q3).

## Questions for David

1. **Webhook target (A) as the default?** It needs one extra container. B and C avoid it at the price of provider-specific code. Recommendation: A, decided by the spike.
2. **CI cost:** the stack is about six containers and takes a few minutes to start. Recommendation: its own CI job, run on pull requests that touch `deploy/reference-idp/`, the identity module or the template, and nightly otherwise.

## Findings

(Filled in by the spike, step 1.)

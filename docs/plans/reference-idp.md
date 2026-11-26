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
| `up.sh` | Starts ZITADEL, its PostgreSQL, login UI and proxy from ZITADEL's official compose files at the version in `ZITADEL_VERSION` (a file in the folder, **`v4.20.6`** when this plan was written, the latest release of 2026-11-25; the spike re-pins it if it needs another) together with the SHA-256 of each downloaded compose file in `ZITADEL_FILES.sha256`, which `up.sh` checks, so a changed tag cannot alter the stack silently. The action API is ZITADEL's **Actions v2** (targets and executions, functions `preaccesstoken` and `preuserinfo`) of that version; the spike records the exact request and response of the version it pins. `up.sh down` keeps the data, `up.sh reset` deletes it. Local secrets are generated on the first run into a git-ignored `.stack/` |
| `compose.override.yml` | Eolent's additions to the official file: a bootstrap machine user and its token path, and the claim target (below) as one more service |
| `bootstrap.sh` | Idempotent, through the management API: the project `eolent`, the roles it asserts into tokens, one web application (authorization code with PKCE, no secret, JWT access tokens), one machine user for service calls, the first organisation with its administrator and a test user |
| `add-tenant.sh <tenant-id> <name>` | Creates an organisation for an existing Eolent tenant, stores the tenant id as the organisation's metadata and creates a first user. This is the step of the stranger test "create a second tenant and a user in it" |
| `claims/` | The claim target (see below) with its tests |

Everything is **local use only**: the test passwords and the signing key of the claim target are generated on the first run into the git-ignored `.stack/` (not into the repository, not into an image), and `up.sh`, `bootstrap.sh` and `add-tenant.sh` refuse to run when `ASPNETCORE_ENVIRONMENT=Production` is set or the ZITADEL domain is not `localhost`. The claim target applies the same guard at start-up (it exits when its environment is `Production`). The folder's README states both guards and where the key lives, so the claim can be checked.

## The `tenant_id` claim: the one risky part

ZITADEL's tokens carry the organisation of the user as `urn:zitadel:iam:user:resourceowner:id` (a number, not a UUID). The kernel wants `tenant_id`, the tenant's UUID. Three ways to get it, in order of preference:

| | How | Cost |
|---|---|---|
| **A. A ZITADEL action (v2) on `preaccesstoken`** (and `preuserinfo`) that adds the claim from the organisation's metadata `tenant_id` | A small HTTP target in the compose file: it receives the function call, reads the metadata, answers with `{"append_claims":[{"key":"tenant_id","value":"<uuid>"}]}`. The identity module and the kernel stay provider-neutral | One more tiny service; the action format of ZITADEL 4.x must be matched (the spike checks it) |
| B. The built-in metadata scope (`urn:zitadel:iam:user:metadata`) with the tenant id stored as **user** metadata | No extra service, but the claim is a base64-encoded value inside an object, so Eolent needs a provider-specific reader | Provider-specific code in the identity module |
| C. A table in Eolent mapping organisation ids to tenant ids | The identity module reads `urn:zitadel:iam:user:resourceowner:id` and looks the tenant up | Provider-specific code and a new entity |

**Recommendation: A**, because the spec's contract ("the token carries `tenant_id`") then holds for every token the setup issues, and B and C put ZITADEL knowledge into the product. The first step is a **spike that proves A on the pinned version**; if the action cannot add the claim to the access token in that version, the plan stops there and the question goes to David with B and C costed. Steps 2 to 4 are written for A; if the spike rules A out, they are **rewritten** (B or C, whichever David picks) in a follow-up change to this plan before any of them starts, and nothing of steps 2 to 4 is built on the assumption that A holds.

**Who may write the metadata.** The claim target trusts the organisation's `tenant_id` metadata, so whoever can write it chooses the tenant of every token of that organisation. The setup therefore (a) writes the metadata only in `add-tenant.sh` and `bootstrap.sh`, with the bootstrap machine user, never giving the organisation's own users a role that can edit organisation metadata (the roles created for the organisations are project roles of the application and have no management rights in ZITADEL), and (b) makes the claim target refuse a tenant id that is already bound to another organisation: it keeps the first binding it sees (organisation id to tenant id) in a small file in the same git-ignored `.stack/` volume, so a restart keeps it (a lost file is a lost guard, and `up.sh reset` deletes both together), and answers with **no** `tenant_id` when two organisations claim the same tenant. The same holds when an organisation later reports a different tenant id than the one bound to it: the target keeps the first binding, answers with no `tenant_id` for that organisation and logs the conflict, so a changed metadata value cannot move an organisation to another tenant (changing a binding is a deliberate operator step: `up.sh reset`, or deleting the entry from the guard file). A deployment that gives organisation administrators management rights in ZITADEL is outside the reference setup and must treat the metadata as a trust boundary (stated in the README).

The claim target is a small program in the repository (a few dozen lines of ASP.NET Core minimal API, tested with the host test tooling, never published, built into an image by the compose file). It validates ZITADEL's request signature (the signing key is created by `bootstrap.sh`) and refuses anything unsigned, because an unsigned endpoint would let anyone mint a tenant id.

## Two sign-in dependencies the setup must keep true

- **Verified e-mail.** The identity module binds an invited principal only by a *verified* e-mail (`email_verified` true). So `bootstrap.sh` and `add-tenant.sh` create every user with the e-mail marked verified in ZITADEL, the scopes of the application include `email`, and the CI check of step 2 asserts that the token (or the userinfo response the host reads) carries `email` and `email_verified: true`. If the spike shows the claim is absent from the access token in that version, the setup requests it by the means the spike finds (a scope, or the action adding it) and the plan records which.
- **A token without `tenant_id` is a host operator's token.** The identity module resolves a token with no tenant claim only against registered host operators, matched by issuer and `sub` (#67). An organisation with no usable binding (no metadata, or a conflicting one) therefore yields tokens that are not tenant tokens: they sign in only if the person is a registered host operator. ZITADEL's `sub` is unique per user, so a user of a tenant organisation cannot match an operator of another organisation; the setup keeps host operators in a **separate "host" organisation** without `tenant_id` metadata, lists their `sub` values in `Identity:Bootstrap:HostOperators`, and the step 3 check asserts that a user of a conflicting organisation gets 401 (no tenant claim, not an operator) and not a host operator's access.

## How a host uses it

`eolent new` already produces `appsettings.json` with the `Identity` block (#68). The reference setup adds `appsettings.ReferenceIdp.json` to the template: the authority (`http://localhost:8080`), the audience (the project id), the claim names (`tenant_id` and the standard ones), and `Identity:AutoProvision` off. The sign-in rules of the identity module (binding by verified e-mail, invitations) are unchanged. With `AutoProvision` off, the principal of the first user of a tenant is created by **invitation**: `add-tenant.sh` asks the host's administrator invitation (`Identity:Bootstrap` or the host operator API, the path of #67) for the tenant's first administrator with the e-mail of the ZITADEL user, and the first sign-in binds that principal by the verified e-mail. The users of step 3 are added the same way (an invitation by the administrator, then sign-in). The end-to-end check of step 3 uses exactly this path and does not turn `AutoProvision` on. `AGENTS.md` and the getting started text of the template say how to run `up.sh`, `bootstrap.sh` and `add-tenant.sh`.

## Steps (one pull request each, each merged before the next)

1. **Spike (PR with the findings in this file's "Findings" section):** run the pinned ZITADEL, prove that an action adds `tenant_id` to an access token for a user and a machine user (function `preaccesstoken`) and to the id token and the userinfo response (function `preuserinfo`; if the id token needs a third function in that version, the spike names it and the claim target handles it), and record the exact request and response of the action target and what happens for a user whose organisation has no metadata (it must get **no** `tenant_id`, which the kernel refuses with 401), and what a user of a **conflicting** organisation (the guard's case) gets in each token; the spike also records that `email` and `email_verified` are present in the access token or userinfo response the host reads (see below).
2. **`deploy/reference-idp/` scripts and the claim target** with tests for the target; a CI job that starts the stack, runs `bootstrap.sh`, requests a token for the test user and asserts the claims `iss`, `aud`, `sub` and `tenant_id`.
3. **Template wiring and the end-to-end check:** a host generated from `eolent-saas` accepts that token, signs the person in through the identity module (with `AutoProvision` off, the sign-in binds the principal that the invitation created) and answers `GET /api/v1/me/access`; `add-tenant.sh` for a second tenant shows that the user of one tenant gets 403 on the other's data.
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

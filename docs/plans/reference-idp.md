# Plan: the reference identity provider (GL4a)

Status: proposed 2026-11-26; spike (step 1) done 2026-11-26, option A holds, see Findings. Item GL4a of the go-live plan (`GO-LIVE-PLAN.md` in the strategy repository, W1, decision Q10; ADR 0005 row in eolent/eolent#56). Builds on the identity module (D14a, merged in #65 to #68) and the tenants module (D15).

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

## How a host uses it

`eolent new` already produces `appsettings.json` with the `Identity` block (#68). The reference setup adds `appsettings.ReferenceIdp.json` to the template: the authority (`http://localhost:8080`), the audience (the project id), the claim names (`tenant_id` and the standard ones), and `Identity:AutoProvision` off. The sign-in rules of the identity module (binding by verified e-mail, invitations) are unchanged. With `AutoProvision` off, the principal of the first user of a tenant is created by **invitation**: `add-tenant.sh` asks the host's administrator invitation (`Identity:Bootstrap` or the host operator API, the path of #67) for the tenant's first administrator with the e-mail of the ZITADEL user, and the first sign-in binds that principal by the verified e-mail. The users of step 3 are added the same way (an invitation by the administrator, then sign-in). The end-to-end check of step 3 uses exactly this path and does not turn `AutoProvision` on. `AGENTS.md` and the getting started text of the template say how to run `up.sh`, `bootstrap.sh` and `add-tenant.sh`.

## Steps (one pull request each, each merged before the next)

1. **Spike (PR with the findings in this file's "Findings" section):** run the pinned ZITADEL, prove that an action adds `tenant_id` to an access token for a user and a machine user (function `preaccesstoken`) and to the id token and the userinfo response (function `preuserinfo`; if the id token needs a third function in that version, the spike names it and the claim target handles it), and record the exact request and response of the action target and what happens for a user whose organisation has no metadata (it must get **no** `tenant_id`, which the kernel refuses with 401).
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

Spike of 2026-11-26 (step 1), run on ZITADEL **v4.20.6** (official compose files fetched at that tag; SHA-256 of `docker-compose.yml` `38221d76e2e86b01fa4b692b87ac2ecce53efe0a33836e69b9d34a120068e12c`, of `.env.example` `558fc7144354456bd82d1ca4f4c074695b260575f24ea3aad7cc2f850823c86c`; the example env file itself says `ZITADEL_VERSION=v4.16.0`, so `up.sh` must set it). Four organisations (two with valid `tenant_id` metadata, one without, one whose metadata repeats the first one's tenant id), a project with one PKCE web application and JWT access tokens, one human user per organisation with a verified e-mail, one machine user, and a claim target written for the spike.

**Result: option A works.** An action adds `tenant_id`, the Eolent tenant UUID read from the organisation's metadata, to the access token, the id token and the userinfo response, for human users (authorization code with PKCE) and for machine users (client credentials). No change to Eolent code or to ZITADEL is needed. Plan steps 2 to 4 stand as written, with these corrections:

1. **Use a `restCall` target, not a `restWebhook`.** ZITADEL calls a `restWebhook` target but ignores what it answers; only `restCall` applies the response. The spike lost time on this: the first run called the target and no claim appeared. `bootstrap.sh` creates the target with `restCall` and `interruptOnError: true` (a failed lookup then fails the token request instead of issuing a token without the claim; the kernel would refuse such a token anyway, but a clear failure is better).
2. **The functions are `preaccesstoken` and `preuserinfo`** (the instance lists exactly `preuserinfo`, `preaccesstoken` and `presamlresponse`). `preaccesstoken` fills the access token; `preuserinfo` fills the id token and the userinfo response. Both executions point at the one target. The request body is `{"function","userinfo","user","org","application", ...}` and the answer is `{"append_claims":[{"key","value"}]}`; keys starting with `urn:zitadel:iam` are reserved and a key the token already has is not overwritten.
3. **The request does not carry the organisation's metadata** (it carries only the user's), only the organisation id, name and primary domain. The claim target therefore reads the metadata itself with `POST /v2/organizations/{id}/metadata/search` (the value is base64) through ZITADEL's API, with a service user's token. The spike used the bootstrap PAT; step 2 creates a dedicated machine user for the target and **checks which instance role it needs at least** (the candidate is the read-only owner role); if no narrower role can read organisation metadata, that is recorded here and the README says so. `add-tenant.sh` sets the metadata with `POST /v2/organizations/{id}/metadata`.
4. **ZITADEL refuses targets on private addresses by default** (`DeniedURL`: since 4.20 `HTTPClient.DenyList` blocks `localhost` and every private and loopback range). For the compose network the override sets `ZITADEL_HTTPCLIENT_DENYLIST` to the cloud-metadata range only (`169.254.0.0/16`); this is the one security setting the reference setup loosens, it is local only, and the README says so. A target on the host (`host.docker.internal`) was refused the same way, so the claim target runs as a container of the compose project (network alias `claims`).
5. **`email`, `email_verified` and `name` are not in the access token** (they are in the id token and the userinfo response). The identity module reads them from the validated access token, so the same `preaccesstoken` call **also appends them** from the `userinfo` object of the request (which has them); the spike checked that the access token then carries `email`, `email_verified: true` and `name`. Without this the invited principal could not be bound.
6. **The signature** is the header `Zitadel-Signature: t=<unix seconds>,v1=<hex>`, an HMAC-SHA256 with the target's `signingKey` (returned once when the target is created) over `"<t>." + body`. The spike target verified it and answered `401` to an unsigned call. Step 2 also rejects a stale `t` (more than five minutes).
7. **The conflict guard works**, and the spike found a bug in its first form: it recorded the conflicting organisation in the organisation-to-tenant map. The store must record a binding **only for the first organisation of a tenant** (the `orgs` map is written only when that organisation owns the tenant), otherwise a later correction of the first organisation's metadata would silently re-bind the second.
8. **Organisation outcomes** (all as the plan wants):

   | Organisation | `tenant_id` in the access token, id token and userinfo |
   |---|---|
   | valid metadata, first user | the tenant UUID |
   | a second organisation of the other tenant | its own tenant UUID (no leak between them) |
   | **no metadata** | **no `tenant_id`**; the token is otherwise normal (with `sub`, `aud`, `urn:zitadel:iam:user:resourceowner:id`), so the kernel refuses it (401) and the identity module treats it as an operator candidate only |
   | **conflicting metadata** (same tenant UUID as an earlier organisation) | **no `tenant_id`**, the conflict is logged by the target, same outcome as no metadata |
9. **Other facts the scripts need:** a human login for tests needs the *login client* PAT (`login-client.pat` in the bootstrap volume) to finalize an authorization request (`POST /v2/oidc/auth_requests/{id}`) after `POST /v2/sessions` with the user's login name and password (the admin PAT is refused with 403 there); session creation answers `201`; the image is distroless, so files of the bootstrap volume are read with a throwaway container; the application is created with `accessTokenType` JWT, `devMode` true for the `http` redirect URI; the audience is the project id through the scope `urn:zitadel:iam:org:project:id:{projectId}:aud`; `sub` is ZITADEL's numeric user id (the identity module maps it).

**Not proved in the spike:** the identity module's sign-in with these tokens (step 3), a service-user role narrower than the owner, the signing-key rotation of a target, and behaviour after a ZITADEL upgrade (the version is pinned, with checksums). The first stack start took about 25 seconds on a laptop (four containers), so the CI cost question of the plan has a small answer: one job of a few minutes.

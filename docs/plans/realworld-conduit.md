# Plan: RealWorld (Conduit) on Eolent (RW)

Status: proposed 2026-11-27. Investigation first (nothing built); scope decided: **backend and frontend**. Starts after the Django-class work of the go-live plan is done (the items under "Prerequisites"), because the point of the exercise is to build the application **with Eolent's own tooling** and to record every place where that tooling is not enough.

## Why

[RealWorld](https://github.com/realworld-apps/realworld) specifies one application, a Medium clone called Conduit, as a fixed HTTP API plus a shared end-to-end suite, so any backend can be combined with any frontend. Two backends pass the whole API suite today (Django Ninja and Nitro with Prisma and Zod). A third, on Eolent, is a measurable comparison with Django for the same application, and it is a second run of the stranger test: a real application built from `eolent new`, `eolent module add`, `eolent entity add --ui`, whose gaps become issues instead of workarounds.

**The application is built by an agent, from the RealWorld inputs alone, through Eolent's own agent surface, and the run is the evidence** (section "How it is built"). That is the claim of [AI-friendliness](https://github.com/eolent/eolent/blob/main/docs/ai-friendliness.md), tested: a coding agent can build on Eolent without guessing. A passing suite shows the application works; the recorded run shows how it was made and what the tooling lacked.

It is not a path to the official RealWorld list (that asks for a framework with at least 300 stars). It is a proof and a regression suite for us.

## What RealWorld asks for

- **API** (`specs/api/openapi.yml`, 19 operations): users and login, current user, profiles and follow, articles (list with `tag`, `author`, `favorited`, `offset`, `limit`; feed; create; get; update; delete), comments, favorites, tags. The Hurl suite (`specs/api/hurl`, 13 `.hurl` files and the runner script `run-hurl-tests.sh`) is the test; the Bruno collection is generated from it. It asserts exact bodies: for example an article has exactly 10 properties, an item of the list 9 (no `body`), an author 4.
- **Frontend** (`specs/e2e`, 12 Playwright spec files and `SELECTORS.md`): the shared stylesheet (Conduit Minimal CSS, MIT) and its class names, fixed routes (`/article/:slug`, `/profile/:username`, `/editor/:slug`, `/settings`, `/tag/:tag`), the exact button texts, `localStorage["jwtToken"]`, `window.__conduit_debug__`, the default avatar.

## Where RealWorld and the Eolent contract disagree

| Topic | RealWorld | Eolent (spec) | Consequence |
|---|---|---|---|
| Path | `/api/users` | `/api/v1/...` | Different prefix, so both can live in one host |
| Bodies | `{ "article": { ... } }` wrappers | plain resources, `items` envelope | Own DTOs |
| Auth header | `Authorization: Token <jwt>` | `Bearer` | Own token reading |
| Validation | `422 {"errors":{"title":["can't be blank"]}}` | `400 problem+json` (and `422` is never validation) | Own error mapping |
| 401, 403, 404, 409 | `{"errors":{"article":["not found"]}}` | `problem+json` with `code` and `traceId` | Same |
| Identifiers | slug, username | UUID | Slug is a unique column |
| Paging | `offset`, `limit` (default 20), `articlesCount` | cursor, `includeTotal` | Offset query next to the keyset one |
| Update | `PUT`, no version | `PATCH` with `If-Match` (428 without) | Update without the precondition |
| Users | the backend registers, hashes passwords, issues JWTs | the identity module authenticates nobody; an external provider does | Accounts of the application, own issuer |

## How it is built: by an agent, on the record

**Inputs.** Only the pinned RealWorld commit: `specs/api/openapi.yml`, the Hurl files, the backend and frontend specification pages (including the HTML templates), `specs/e2e` with `SELECTORS.md`, the shared stylesheet and default avatar. Nothing else: the agent does not read other RealWorld implementations (Django Ninja, Nitro, the .NET one), so the result is not a translation and the run is clean.

**Tools.** Only Eolent's agent surface: the `eolent` MCP server (`new_application`, `add_module`, `add_entity`, `add_web_project`, `sync_web_client`, `add_migration`, `list_modules`, `get_manifest`, `list_operations`, `search_docs`, `read_doc`; C4) or the same commands with `--json`; the `AGENTS.md` and `llms.txt` that the template and each module ship; and the checks that fail fast (build with warnings as errors, analyzers, architecture tests, `--manifests=check`). Anything else the agent needs and cannot find there is a finding.

**Oracle.** The loop is run, read the failure, fix: `hurl` for the API, Playwright for the site. The agent is told which suite to make pass and nothing about how.

**What is generated and what is written.** Deterministic generators do what they can: `eolent entity add` (backend of an entity) and `--ui` (its admin screens). The agent writes what no generator can derive from the inputs: the RealWorld surface and its error mapping, the accounts and token issue, slugs, feed, favorite and follow counts, the public site. The OpenAPI of RealWorld gives the shapes, not these rules; the Hurl files give the rules. If run 1 shows that much of the agent's time goes to a mechanical part (for example the DTOs and routes of the surface from `openapi.yml`, or an `entity add` that reads a schema), that becomes a candidate generator in the CLI, decided from the log and not before.

**The brief** (`agent/brief.md`, committed) says what to build, which suites decide, and the constraints that matter more than passing: the security rules of decision 4, two surfaces over one domain (decision 1), no change to the kernel or the specification. Decisions 3 to 6 are what the brief asks for, not a script: the agent may find another way if the oracle and the checks hold, and every deviation is written in the run's notes.

**Recording.** A harness script (`agent/run.sh`) runs the agent headless in an empty folder with a pinned Eolent version and the pinned RealWorld commit, and keeps: the brief, every tool call and result (the client's JSON stream; secrets removed by the same redaction the MCP server uses), the red-to-green history of the suites, wall time and tokens, and a `PROVENANCE.md` (model, client, Eolent version, RealWorld commit, run id). Each run is committed under `agent/runs/<id>/`. The repository is the output of the accepted run, so anyone can check that the code was made by that run and by nothing else.

**No hand edits.** A human writes the brief, reviews and accepts. A human does not edit the application. If the agent cannot finish, the fix goes into Eolent (a template, a generator, `AGENTS.md`, `llms.txt`, an MCP tool, the documentation) in the repository that owns it, and the stage is run again. Every human intervention is logged with its reason. The accepted run has none.

**Replay.** A manual (and optionally nightly) workflow `agent-build` repeats the accepted run from an empty folder and reports the pass rate of three runs; it is not a merge gate (it costs money and the agent is not deterministic). The report states the variance instead of hiding it. A rerun after an Eolent change shows whether the change helped: run 1 is the baseline, the accepted run is the last.

**The agent is the stranger.** The stranger test of the go-live plan uses a developer; this uses an agent with the same rule: empty folder, documentation and tools only. It does not replace the developer run, and the two together are the evidence for the claim.

## Decisions (change by editing this file)

1. **Two surfaces over one domain.** A `Conduit` module holds the domain and the use cases. Its **native** API is an ordinary Eolent module API under `/api/v1` (OpenAPI, manifest, conformance, generated admin screens). A **RealWorld surface** under `/api/*` is plain minimal-API code in the module's Api project, calling the same application services, so the rules exist once. The check that every endpoint is an `EolentOperation` applies to `/api/v1/` only (`OpenApiChecks.Check` in `src/Eolent.Kernel.AspNetCore/OpenApi.cs`: it reports an undeclared endpoint under `/api/v1/` and looks at no other path), so the surface needs no change to the kernel or the specification. The specification does not bend to RealWorld.
2. **Its own repository**, `eolent-realworld` (the application, `agent/` with the brief, harness and recorded runs, and the pinned references), created with `eolent new Conduit --web` from the packed packages (the local-feed way of `check-templates-external.sh` until the packages are on nuget.org and npm). RealWorld expects a dedicated repository with a README, and a separate repository proves the external-application path that samples inside `eolent-dotnet` do not. Private until the code repositories go public.
3. **Single tenant.** One tenant (created by the `Tenants:Bootstrap` setting, read in `src/Eolent.Tenants/Eolent.Tenants.Api/TenantsBootstrap.cs`) holds everything; the RealWorld surface runs in it. All entities stay tenant-scoped, as `entity add` generates them. One site per tenant is possible later and is not tested.
4. **Accounts are an entity of the module, not identity principals.** `Account` (username, email, password hash, bio, image). The password hash uses PBKDF2 (`Rfc2898DeriveBytes.Pbkdf2`, in `System.Security.Cryptography` of the .NET runtime: no package, so no row in ADR 0005 and nothing for the licence scan; RW1 confirms it with `build/check-packages.py` and the scan); the audit log redacts a property named `...Hash` (its own addition to the specification), but **events keep the specification's narrower rule** (`AuditRedaction.IsSpecSecret`: no `hash` suffix), so the hash must also be listed in the `Account` entity's `sensitiveProperties` in `module.json` **and** never be put in any event payload (the account events carry the id and the username only). Generated list and detail views must not show it: it is left out of the response records of the native API. The host issues its own JWT (HS256, claims `sub`, `tenant_id`); the signing key is a secret of the deployment (an environment variable or a secret store, never a committed file; the repository's sample setting is a development-only value that a Production host refuses) and a bearer handler reads both `Token` and `Bearer`. Authors edit what they own by an ownership check in the use case; the permission set (`Conduit.*`) is held by a small `IGrantStore` that gives every account the member set and a flagged account the moderator set. **The identity module is not installed in this application** (the tenants, audit and localization modules are): its sign-in transformation maps every token of an issuer that is not in `Identity:Issuers` to one of its own principals and answers 401 to a person it does not know, which would refuse our own tokens, and `Identity:Issuers` is refused in Production (`IdentitySignInTransformation.cs` and `IdentityStartup.cs` in `src/Eolent.Identity/Eolent.Identity.Api/`). What the module would give (`GET /api/v1/me/access`) is mapped by the application itself with `MapEolentAccess("conduit")`, and the grants come from the application's `IGrantStore`. **Who may read an account:** a member holds no `Conduit.Accounts.*` permission. A member reads its own account through `GET /api/user` and `PUT /api/user` (the caller's own record, by `sub`), and other people only as a profile (username, bio, image, following), which is public data served without that permission; an e-mail address is never in a profile, an article's author, a comment or any list. Only the moderator set holds `Conduit.Accounts.Read` and `Conduit.Accounts.Update`, so the native account list and the admin screen are the moderator's. This is the largest unknown and is the first spike (S1).
5. **Errors of the surface are mapped in a branch of the pipeline** (`UseWhen` on `/api` but not `/api/v1`) that turns `EolentException` and validation exceptions into the RealWorld shape: field messages `can't be blank`, `is invalid`, `has already been taken` (the three the suite asserts), `{"token":["is missing"]}` for 401, `{"<resource>":["forbidden"|"not found"]}` for 403 and 404, status 422 for validation and 409 for a taken username or email. The status codes follow the suite, not the shape of a validation error: a taken username or email is **409** with `{"errors":{"username":["has already been taken"]}}` (`errors_auth.hurl` asserts HTTP 409 for both, and the OpenAPI lists 409 `ConflictError` for `POST /users`), while an empty or malformed field is 422. English only; the native API stays localized.
6. **Domain rules the Hurl tests fix:** duplicate titles are allowed and each gets a unique slug; the slug does not change when the title changes; `tagList` keeps the order it was sent; a list item has no `body`; newest first. Favorites and follows are join tables (unique pair), tags are rows of an article-tag table; the list counts come from queries, not stored counters.
7. **Which entities come from `entity add`:** `Account`, `Article`, `Comment` (they get native endpoints, permissions and, with `--ui`, admin screens). `Favorite`, `Follow` and `ArticleTag` are written by the agent (the C2 plan names references and rules as what the command does not do) and have no native endpoint.
8. **Two web projects.**
   - `web/` is the admin from the `eolent-web` template: shell and the generated screens of `Account`, `Article`, `Comment`, so a moderator lists and removes articles and comments, and a member without the moderator permission has no remove button. The screens are gated by the native API's own permissions (`Conduit.Articles.*`, `Conduit.Comments.*`, `Conduit.Accounts.*`, read from `GET /api/v1/me/access`), which the same `IGrantStore` answers for both surfaces: every account holds the member set (read, and create and update of its own articles and comments; no `Conduit.Accounts.*`), and only a flagged account holds the moderator set (delete of any article or comment, read and update of accounts). A member who signs in to the admin therefore sees the screens they may read and no remove button. Its sign-in is an `AuthSession` that logs in through `POST /api/users/login` (the kit's `AuthSession` is the only thing it knows about authentication).
   - `site/` is the **public Conduit site**: Vite, React 19, TanStack Router and Query, the shared RealWorld stylesheet, fonts and Ionicons, **no** Tailwind, `@eolent/ui` or `@eolent/shell` (they are an admin kit and cannot produce the markup the E2E selectors name). It reuses `@eolent/core` (auth session, React bindings) and `@eolent/api-client` where they fit. The client assumes problem details, so either a small general change of the kit (an error-parser option, in its own pull request in `eolent-react`) or a local wrapper of about 60 lines; decided in S2.
9. **Tests and pins.** The RealWorld commit is pinned in `build/realworld-ref.txt` (as the hub and kit commits are pinned elsewhere); CI downloads `specs/api/hurl` and `specs/e2e` at that commit rather than copying them, and runs `hurl` against the host with a PostgreSQL service, then Playwright against the built site. The shared stylesheet and the default avatar are MIT-licensed and are shipped with their notice.

## Prerequisites (the "Django-class" work this waits for)

GL1 (`entity add --ui`, `eolent new --web`: GL1a, GL1b and the GL1c documentation are merged; the browser proof GL1d is open and does not block this plan: RW5 has its own test of the admin screens), C2 (`entity add`, built), and the first alpha publish (GL3) or the local-feed install. D14a and the ZITADEL reference setup are **not** needed: this application authenticates its own accounts, and that choice is itself a finding about running Eolent without an external provider.

## Spikes (before the first build pull request; findings are appended here)

- **S1, identity.** In a scratch application from `eolent-saas`: a JWT issued by the host reaches the kernel with `sub` and `tenant_id`; a custom `IGrantStore` coexists with the identity module (or the module is left out); `UseEolentAuthenticationCheck` accepts the `Token` scheme through a bearer event; optional authentication on a public operation (an article read with and without a token) works; and the three secrets stay secret: the password hash is absent from every event envelope, audit entry and native response, and `sensitiveProperties` plus the response records really remove the hash from the native API (the `Account` response record has no hash property, the generated list and detail screens show none, and the OpenAPI description names none), and **a Production host fails at startup** when the signing key is missing, shorter than the algorithm needs, or equal to the development value (a test starts the host in the Production environment with each and expects the failure; no such check exists in the kernel today, so it is written in the application's own startup, as `IdentityStartup` does for its seed); the identity module's absence is tested too (a token of the application's issuer reaches an operation with `sub` and `tenant_id`, and `me/access` answers for it); and **no member can read another account**: a member's call to the native account list or get is 403, and a profile, an article, a comment and a list contain no e-mail address.
- **S2, the surface.** The scope of the endpoint check is confirmed by a test that maps an undeclared `/api/users` endpoint and an undeclared `/api/v1/x` endpoint (only the second is reported); a `/api` branch with the error mapping returns the five shapes above and leaves `/api/v1` untouched; the exact property counts are easy to hold with records; decide wrapper or kit change for the site's client.
- **S3, use cases without the precondition.** The generated service's update path, called with no expected version (last write wins), and an offset list next to the keyset one.
- **S4, the agent surface.** A dry run of the harness on a task of ten minutes (scaffold the `Account` entity and read its `AGENTS.md`) with only the MCP tools and documents: does the agent find `add_entity`, understand the refusal when a step is missing, and know the next step without guessing? Gaps are fixed in Eolent before RW1, because every one of them would otherwise be a human intervention later. The recording works (calls, results, redaction, size).

If a spike shows that a kernel change is needed, it becomes its own pull request there, with a hub change first if the specification is involved.

## Order of work (one pull request each, merged before the next)

Each stage after RW1 is an **agent run** against a subset of the oracle: the pull request carries the code the run produced and the recorded run under `agent/runs/`, and review reads the transcript as well as the diff.

1. This plan.
2. Spikes S1 to S4: findings added to this file; Eolent gaps they show are fixed in their own repositories first.
3. RW1: the repository, the brief, the harness and the recording, the pinned references, CI that installs the packed packages and runs the oracle; the first stage run: `Account`, register, login, current user, update user, token issue and read, the error branch. Hurl: `auth`, `errors_auth`.
4. RW2: profiles and follows. Hurl: `profiles`, `errors_profiles`.
5. RW3: `Article` and `ArticleTag`: create, read, update, delete, list with filters and offset, feed, tags. Hurl: `articles`, `errors_articles`, `pagination`, `feed`, `tags`.
6. RW4: `Comment` and `Favorite`. Hurl: `comments`, `favorites`, `errors_comments`, `errors_authorization` (all 13 files now run in CI).
7. RW5: the native surface checked: `--manifests=check`, the conformance suite against `/api/v1`, the generated admin screens and their tests.
8. RW6: the public site, sign-in and registration, home feed and tags, pagination (Playwright: `auth`, `navigation`, `health`).
9. RW7: article page, editor, profile, settings, comments, favorites and follow; `__conduit_debug__` (the rest of the Playwright files).
10. RW8: compose file with PostgreSQL, host and the built site; README.
11. RW9: **the full run**: the agent builds everything from an empty folder with no human intervention, passes both suites, and is committed as the accepted run with the replay report of three runs and the findings report with the metrics of run 1 against the accepted run.

## Definition of done

- Every Hurl file of the pinned RealWorld commit passes against the host.
- Every Playwright file of the pinned commit passes against the site.
- The native API passes the Eolent conformance suite and `--manifests=check`; the admin screens have the permission test (a member has no remove button).
- The application in the repository is the output of the accepted run: `PROVENANCE.md` and `agent/runs/<id>/` hold the brief, the recorded tool calls and results, the red-to-green history, time and tokens, and the log of human interventions, which is empty for the accepted run.
- Members cannot see other accounts: a member's call to the native account list or get returns 403, and no profile, article, comment or list contains an e-mail address (a test of the accepted run, from S1).
- The replay report: three runs from an empty folder with the same brief, their pass rates and where they differ.
- A findings list: each place where the generated code, the kit or the documentation was not enough, as an issue in the repository that owns it, with the time it cost in the run. This list and the recorded run, not the passing suites, are the reason for doing the work.

## What this does not do

- A public deployment, moderation tooling beyond remove, image upload, or the mobile specification.
- A change to the Eolent specification to match RealWorld.
- A hand edit of the application, or a read of another RealWorld implementation, before the accepted run.
- Multi-tenant Conduit, or login through the reference identity provider.

## Open choices for review

- **Repository home.** `eolent-realworld` as proposed, or `samples/conduit` in `eolent-dotnet` (cheaper, but it hides the external-application path and puts a node build into this repository's CI).
- **Accounts versus identity principals** (decision 4): if S1 shows the identity module can carry end users cheaply, the `Account` entity shrinks to the profile and the module owns sign-in mapping.
- **Native surface scope.** Only `Account`, `Article` and `Comment` are exposed; if the admin needs favorites or follows, they join the list.
- **Agent client and budget.** The harness is written for any client that can run headless with MCP and a JSON event stream (Claude Code's `-p` mode with stream output is the first target). Who pays for the replay workflow and how often it runs (manual only, or nightly) is a decision for the maintainers; the plan assumes manual.
- **How strict "no hand edits" is for the early stages.** Decided 2026-11-27 (maintainer): as written. Stages RW2 to RW8 may carry logged interventions while the tooling is still being fixed; only the accepted run (RW9) must have none.
- **Candidate generators.** Whether the surface's DTOs and routes from `openapi.yml`, or `entity add` from a schema, become CLI items is decided from the run log after RW4, not now.

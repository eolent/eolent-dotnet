# Plan: RealWorld (Conduit) on Eolent (RW)

Status: proposed 2026-11-27. Investigation first (nothing built); scope decided: **backend and frontend**. Starts after the Django-class work of the go-live plan is done (the items under "Prerequisites"), because the point of the exercise is to build the application **with Eolent's own tooling** and to record every place where that tooling is not enough.

## Why

[RealWorld](https://github.com/realworld-apps/realworld) specifies one application, a Medium clone called Conduit, as a fixed HTTP API plus a shared end-to-end suite, so any backend can be combined with any frontend. Two backends pass the whole API suite today (Django Ninja and Nitro with Prisma and Zod). A third, on Eolent, is a measurable comparison with Django for the same application, and it is a second run of the stranger test: a real application built from `eolent new`, `eolent module add`, `eolent entity add --ui`, whose gaps become issues instead of workarounds.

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

## Decisions (change by editing this file)

1. **Two surfaces over one domain.** A `Conduit` module holds the domain and the use cases. Its **native** API is an ordinary Eolent module API under `/api/v1` (OpenAPI, manifest, conformance, generated admin screens). A **RealWorld surface** under `/api/*` is plain minimal-API code in the module's Api project, calling the same application services, so the rules exist once. The check that every endpoint is an `EolentOperation` applies to `/api/v1/` only (`OpenApiChecks.Check` in `src/Eolent.Kernel.AspNetCore/OpenApi.cs`: it reports an undeclared endpoint under `/api/v1/` and looks at no other path), so the surface needs no change to the kernel or the specification. The specification does not bend to RealWorld.
2. **Its own repository**, `eolent-realworld`, created with `eolent new Conduit --web` from the packed packages (the local-feed way of `check-templates-external.sh` until the packages are on nuget.org and npm). RealWorld expects a dedicated repository with a README, and a separate repository proves the external-application path that samples inside `eolent-dotnet` do not. Private until the code repositories go public.
3. **Single tenant.** One tenant (the `Tenants:Bootstrap` mechanism) holds everything; the RealWorld surface runs in it. All entities stay tenant-scoped, as `entity add` generates them. One site per tenant is possible later and is not tested.
4. **Accounts are an entity of the module, not identity principals.** `Account` (username, email, password hash, bio, image). The password hash uses PBKDF2 from the base class library (no new dependency, ADR 0005); the audit log redacts a property named `...Hash` (its own addition to the specification), but **events keep the specification's narrower rule** (`AuditRedaction.IsSpecSecret`: no `hash` suffix), so the hash must also be listed in the `Account` entity's `sensitiveProperties` in `module.json` **and** never be put in any event payload (the account events carry the id and the username only). Generated list and detail views must not show it: it is left out of the response records of the native API. The host issues its own JWT (HS256, claims `sub`, `tenant_id`); the signing key is a secret of the deployment (an environment variable or a secret store, never a committed file; the repository's sample setting is a development-only value that a Production host refuses) and a bearer handler reads both `Token` and `Bearer`. Authors edit what they own by an ownership check in the use case; the permission set (`Conduit.*`) is held by a small `IGrantStore` that gives every account the member set and a flagged account the moderator set. This is the largest unknown and is the first spike (S1).
5. **Errors of the surface are mapped in a branch of the pipeline** (`UseWhen` on `/api` but not `/api/v1`) that turns `EolentException` and validation exceptions into the RealWorld shape: field messages `can't be blank`, `is invalid`, `has already been taken` (the three the suite asserts), `{"token":["is missing"]}` for 401, `{"<resource>":["forbidden"|"not found"]}` for 403 and 404, status 422 for validation and 409 for a taken username or email. The status codes follow the suite, not the shape of a validation error: a taken username or email is **409** with `{"errors":{"username":["has already been taken"]}}` (`errors_auth.hurl` asserts HTTP 409 for both, and the OpenAPI lists 409 `ConflictError` for `POST /users`), while an empty or malformed field is 422. English only; the native API stays localized.
6. **Domain rules the Hurl tests fix:** duplicate titles are allowed and each gets a unique slug; the slug does not change when the title changes; `tagList` keeps the order it was sent; a list item has no `body`; newest first. Favorites and follows are join tables (unique pair), tags are rows of an article-tag table; the list counts come from queries, not stored counters.
7. **Which entities come from `entity add`:** `Account`, `Article`, `Comment` (they get native endpoints, permissions and, with `--ui`, admin screens). `Favorite`, `Follow` and `ArticleTag` are written by hand (the C2 plan names references and rules as what the command does not do) and have no native endpoint.
8. **Two web projects.**
   - `web/` is the admin from the `eolent-web` template: shell and the generated screens of `Account`, `Article`, `Comment`, so a moderator lists and removes articles and comments, and a member without the moderator permission has no remove button. The screens are gated by the native API's own permissions (`Conduit.Articles.*`, `Conduit.Comments.*`, `Conduit.Accounts.*`, read from `GET /api/v1/me/access`), which the same `IGrantStore` answers for both surfaces: every account holds the member set (read, and create and update of its own), and only a flagged account holds the moderator set (delete of any article or comment, list of accounts). A member who signs in to the admin therefore sees the screens they may read and no remove button. Its sign-in is an `AuthSession` that logs in through `POST /api/users/login` (the kit's `AuthSession` is the only thing it knows about authentication).
   - `site/` is the **public Conduit site**: Vite, React 19, TanStack Router and Query, the shared RealWorld stylesheet, fonts and Ionicons, **no** Tailwind, `@eolent/ui` or `@eolent/shell` (they are an admin kit and cannot produce the markup the E2E selectors name). It reuses `@eolent/core` (auth session, React bindings) and `@eolent/api-client` where they fit. The client assumes problem details, so either a small general change of the kit (an error-parser option, in its own pull request in `eolent-react`) or a local wrapper of about 60 lines; decided in S2.
9. **Tests and pins.** The RealWorld commit is pinned in `build/realworld-ref.txt` (as the hub and kit commits are pinned elsewhere); CI downloads `specs/api/hurl` and `specs/e2e` at that commit rather than copying them, and runs `hurl` against the host with a PostgreSQL service, then Playwright against the built site. The shared stylesheet and the default avatar are MIT-licensed and are shipped with their notice.

## Prerequisites (the "Django-class" work this waits for)

GL1 (`entity add --ui`, `eolent new --web`: GL1a, GL1b and the GL1c documentation are merged; the browser proof GL1d is open and does not block this plan: RW5 has its own test of the admin screens), C2 (`entity add`, built), and the first alpha publish (GL3) or the local-feed install. D14a and the ZITADEL reference setup are **not** needed: this application authenticates its own accounts, and that choice is itself a finding about running Eolent without an external provider.

## Spikes (before the first build pull request; findings are appended here)

- **S1, identity.** In a scratch application from `eolent-saas`: a JWT issued by the host reaches the kernel with `sub` and `tenant_id`; a custom `IGrantStore` coexists with the identity module (or the module is left out); `UseEolentAuthenticationCheck` accepts the `Token` scheme through a bearer event; optional authentication on a public operation (an article read with and without a token) works; and the three secrets stay secret: the password hash is absent from every event envelope, audit entry and native response, and `sensitiveProperties` plus the response records really remove the hash from the native API (the `Account` response record has no hash property, the generated list and detail screens show none, and the OpenAPI description names none), and the signing key is read from the environment and refused as a committed development value in Production.
- **S2, the surface.** The scope of the endpoint check is confirmed by a test that maps an undeclared `/api/users` endpoint and an undeclared `/api/v1/x` endpoint (only the second is reported); a `/api` branch with the error mapping returns the five shapes above and leaves `/api/v1` untouched; the exact property counts are easy to hold with records; decide wrapper or kit change for the site's client.
- **S3, use cases without the precondition.** The generated service's update path, called with no expected version (last write wins), and an offset list next to the keyset one.

If a spike shows that a kernel change is needed, it becomes its own pull request there, with a hub change first if the specification is involved.

## Order of work (one pull request each, merged before the next)

1. This plan.
2. Spikes S1 to S3: findings added to this file.
3. RW1: the repository (`eolent new Conduit --web`, CI that installs the packed packages), the `Account` entity, register, login, current user, update user; token issue and read; the error branch. Hurl: `auth`, `errors_auth`.
4. RW2: profiles and follows. Hurl: `profiles`, `errors_profiles`.
5. RW3: `Article` and `ArticleTag`: create, read, update, delete, list with filters and offset, feed, tags. Hurl: `articles`, `errors_articles`, `pagination`, `feed`, `tags`.
6. RW4: `Comment` and `Favorite`. Hurl: `comments`, `favorites`, `errors_comments`, `errors_authorization` (all 13 files now run in CI).
7. RW5: the native surface checked: `--manifests=check`, the conformance suite against `/api/v1`, the generated admin screens and their tests.
8. RW6: the public site, sign-in and registration, home feed and tags, pagination.
9. RW7: article page, editor, profile, settings, comments, favorites and follow; `__conduit_debug__`.
10. RW8: the Playwright suite in CI (compose file with PostgreSQL, host and the built site), README, and the findings report.

## Definition of done

- Every Hurl file of the pinned RealWorld commit passes against the host.
- Every Playwright file of the pinned commit passes against the site.
- The native API passes the Eolent conformance suite and `--manifests=check`; the admin screens have the permission test (a member has no remove button).
- A findings list: each place where the generated code, the kit or the documentation was not enough, as an issue in the repository that owns it, with the time it cost. This list, not the passing suites, is the reason for doing the work.

## What this does not do

- A public deployment, moderation tooling beyond remove, image upload, or the mobile specification.
- A change to the Eolent specification to match RealWorld.
- Multi-tenant Conduit, or login through the reference identity provider.

## Open choices for review

- **Repository home.** `eolent-realworld` as proposed, or `samples/conduit` in `eolent-dotnet` (cheaper, but it hides the external-application path and puts a node build into this repository's CI).
- **Accounts versus identity principals** (decision 4): if S1 shows the identity module can carry end users cheaply, the `Account` entity shrinks to the profile and the module owns sign-in mapping.
- **Native surface scope.** Only `Account`, `Article` and `Comment` are exposed; if the admin needs favorites or follows, they join the list.

# Plan: `eolent entity add --ui` (GL1)

Status: proposed 2026-11-26; GL1a built in #78, GL1b in #79, GL1c (the proof, in eolent-react's CI as `web`: eolent-react#63; the MCP tools gain `ui` and `web`) 2026-11-26; GL1d (the browser test) built 2026-11-27 (this file, section "GL1d"; the generator; two corrections from building it are marked **As built** below). Item GL1 of the go-live plan (the go-live plan, W1, blocker B2, decision Q4). Builds on C2 (`eolent entity add`, `docs/plans/cli-entity-add.md`) and the frontend kit (`eolent-react`, the conventions of `@eolent/parties`).

## Why

After `eolent entity add Ticket --module Tracker` the backend has the entity, its permissions, its endpoints and tests, and the application has **no screens** for it. Django gives an admin for free; the stranger test (`STRANGER-TEST-PROTOCOL.md`, steps 5 and 6) asks for "generated screens for both entities, sign in to the web application, create a ticket and a comment" and a user with only the read permission who cannot create. Decision Q4 (David, 2026-11-25): **generated, readable screens per entity**, in the same conventions as `@eolent/parties`; a generic runtime admin only if pilots ask.

## What is missing besides the generator

An application made with `eolent new` has **no web project at all**. The screens need somewhere to live and something that signs the person in, shows the shell, and gives the pages a typed client. So GL1 has three parts, in this order:

| Part | What | Repository |
|---|---|---|
| GL1a | The web project: a template `eolent-web` (and `eolent new --web`, **off by default** until the kit is on npm: see the open choice below) | eolent-dotnet (templates, CLI), eolent-react (small kit changes below) |
| GL1b | The generator: `eolent entity add ... --ui` and `eolent module add ... --ui` | eolent-dotnet (CLI) |
| GL1c | The proof in CI: generate an application with a web project and two entities, type-check, test and build it | eolent-dotnet (`build/`, CI) |
| GL1d | The proof in a browser (Playwright): sign in at the reference provider, create a ticket, a read-only user has no create button. Built after GL1c: `build/check-web-template.sh <tarballs> --browser`, see the section GL1d | eolent-dotnet (`build/`, CI) |

## GL1a: the web project

`web/` next to `src/` and `tests/` in the application's solution folder: a Vite + React 19 + Tailwind 4 application using `@eolent/api-client`, `@eolent/core`, `@eolent/shell` and `@eolent/ui` from npm, written with the sign-in of the reference identity provider in mind (GL4a):

- `src/main.tsx`, `src/App.tsx`: the shell (`Shell`), `AuthProvider` with `createOidcSession` (authorization code with PKCE; the settings are `VITE_AUTHORITY`, `VITE_CLIENT_ID`, `VITE_AUDIENCE`, defaults of the reference setup: `http://localhost:8080`, the client and project id printed by `deploy/reference-idp/bootstrap.sh`; `web/.env.example` shows them), the access from `GET /api/v1/me/access`, the translator from the backend's localization resources, light and dark. No token picker (GL2 removes the sample's); a reload keeps the session (the OIDC session lives in `sessionStorage`; the GL2 item for silent renewal applies to this project when it lands).
- `src/modules/index.ts`: the registry and the message catalog; one line per module (`registry.register(trackerModule())`), edited by the generator.
- `src/client.ts`: `createClient<paths>` over `src/generated/schema.d.ts`, **generated** from the host's OpenAPI description by `openapi-typescript` (`npm run api:generate`); `web/openapi/v1.json` is the description, committed (so a pull request shows an API change), and refreshed by `eolent web sync`, which runs the host with `--openapi=<file>` (new: the template host writes its description and exits, needing no database, like `--manifests=check`).
- `package.json` scripts: `dev`, `build`, `typecheck`, `test` (vitest, jsdom), `api:generate`.
- The kit packages are not on npm yet (GL3). Until they are, `check-web-template.sh` installs the tarballs of a pinned `eolent-react` commit (`build/eolent-react-ref.txt`, the same way the hub commit is pinned), exactly as `consumer-smoke.ts` of eolent-react does; the template's `package.json` names the released version range.

Kit changes this needs (one small `eolent-react` pull request, before GL1b): `Fields` gains the types `checkbox` (bool) and `datetime`; `numberOrNull` and `integerOrNull` move from an internal file of `@eolent/invoicing` (`numbers.ts`, not exported by the package, so nothing outside the repository imports it and no re-export or major version is needed) to `@eolent/shell/forms`, with a new `booleanOrNull` (the generated pages and the invoicing screens share them); a changeset gives `@eolent/shell` and `@eolent/invoicing` a minor bump of the lockstep alpha version; the package builds are checked to be installable from tarballs (they are, `consumer-smoke.ts`).

## GL1b: what the generator writes

**As built:** the list has no search box, because the list endpoints that `entity add` generates take `limit` and `cursor` and no `q` (a search is added with the endpoint's `ListQuerySpec`, then the page); and the embedded text templates are `src/Eolent.Cli/WebTemplates/*.txt` (the files of the web project that every entity shares, `fields.ts` and `test-support.tsx`, are in the `eolent-web` template).

Per entity, in `web/src/modules/<module>/` (kebab-case file names), following the shape of `companies.tsx`:

| File | Content |
|---|---|
| `<entity>.tsx` | One page component: **list** (load more, empty state, table of the first five fields, a link per row to `/<plural>/:id`), **create dialog** (one `Idempotency-Key` per form, submit disabled while running, backend errors under their fields, `noValidate`), **detail card** (form with the loaded values, `If-Match` from the loaded resource, a refusal with 412 shows the stale notice and keeps the typed values, `useUnsavedChanges`). Controls need their permission (`Allowed`: `<Module>.<Plural>.Create`, `.Update`). The page is exported as `<Entity>Page` and is the component of both routes |
| `<entity>.messages.ts` | English and Czech texts (the Czech block is complete except the entity's own words), every key `<module>.<entity>.*`, so a developer translates by editing a file |
| `<entity>.test.tsx` | Component tests with a fake client: the list loads and shows a row, a create sends an `Idempotency-Key` and shows a field error from a 422, a change sends `If-Match`, a user without the create permission has no create button |
| `index.ts` of the module (created with the first entity, extended by the next) | `<module>Module()`: routes `/<plural>` and `/<plural>/:id`, a menu entry, a "+ Create" entry, a "Go to" search; `<module>Messages` |

And two **edits** of existing files, idempotent text edits as `HostWiring` does: the module registration line and the messages registration in `web/src/modules/index.ts`; and the new routes in the module's `index.ts`.

Field mapping (type → control, request value): `string` of length up to 200 text, longer a textarea, e-mail names (a field called `email`) an `email` input; `int` and `long` a `integer` field sent with `integerOrNull`; `decimal` a `decimal` field sent with `numberOrNull`; `bool` a `checkbox`; `date` a `date` field; `datetime` a `datetime` field; `guid` text. A required field is marked; the backend's validators decide validity (the browser does not validate, as in Parties). The table shows the first five fields; `createdAt` is last.

Rules for the output: the same conventions as Parties and nothing invented (every import is a kit export that Parties uses); readable (no generated-code banner noise beyond one comment line, no abstraction beyond what the page needs, so a developer edits the file); never overwrites (a file that exists is skipped when equal and refused when different, as C2), `--dry-run`, `--json`, exit codes as C2. `--web <folder>` defaults to `web`; a missing web project is exit 2 with the one-line fix (`eolent web add`, which creates it from the template, or `eolent new --web`). The generator only writes and edits files: it needs no network and runs neither npm nor dotnet. The generated page type-checks against the host's description, which `eolent web sync` refreshes (it runs the host with `--openapi=<file>`, then `npm run api:generate` in `web/`; it needs the .NET build, node and the web project's installed dependencies, and says which is missing and exits 1 when one is). The report of `entity add --ui` ends with that command as its `next` step, so the order is: `eolent entity add ... --ui`, `eolent web sync`, `npm run typecheck`.

It does not create backend files (that is C2, unchanged) and does not generate a screen for a module the application did not write (the platform modules' screens are R7 to R11).

## GL1c: the proof

CI job `web (template, generator and screens)`: pack the .NET packages into a local feed, install the web tarballs of the pinned `eolent-react` commit, `eolent new Tickets --web`, `eolent module add Tracker --entity Ticket --ui`, `eolent entity add Comment --module Tracker --field ticket:guid:required --field text:string:required --ui`, then `eolent web sync`, `npm run typecheck`, `npm test` (the generated tests), `npm run build`. The job fails if a generated page does not compile against the real description. The later end-to-end evidence (sign in at the reference provider, create a ticket in a browser, a read-only user without the create button) is GL1d (a Playwright test, once the reference stack and the web project run together in CI), and the stranger test.

## GL1d: the browser proof

`build/check-web-template.sh <tarballs> --browser` goes on after the checks of GL1c with `build/web-browser/run.sh <the generated application>`, which needs Docker and a reference identity provider that is up and bootstrapped (`deploy/reference-idp/up.sh`, `bootstrap.sh`; the proof creates nothing at the provider, so the stack may be used again):

1. A PostgreSQL in Docker and the generated host (`Release` build, `deploy/reference-idp/host-env.sh` for the settings, `Identity:AutoProvision` off), then the web project's Vite dev server with `web-env.sh` as `.env.local` (the dev server proxies `/api`, so the host needs no CORS setting). The host and the web server listen on `127.0.0.1:5189` and `localhost:5173` (the redirect URI of the reference client).
2. The tenant's data through the API as the administrator of Acme: a role `Ticket reader` with `Tracker.Tickets.Read` only, and an invitation of `user@acme.test` with that role. The reader's first call binds the invitation, and the script checks that the reader's access holds `Tracker.Tickets.Read` and not `Tracker.Tickets.Create`, so a failing browser test is not a failing setup.
3. Playwright (`build/web-browser`, its own `package.json` and lock file, Chromium only, one worker, no retries) with these tests in file order: a wrong password stays at the identity provider's login page; the administrator signs in through the provider's login pages, creates a ticket in the generated create form (an empty required field sends nothing, says so under the field, and takes the focus), sees it open at `/tickets/<id>` and in the list, and finds it again after a reload (the session and the record survive); the header names the tenant and the account menu shows the e-mail and the tenant and closes with Escape, returning the focus; the reader signs in, sees the ticket in the list, has **no** "New ticket" button, and in the detail has nothing to type into and no Save or Edit button; then sign-out and the refused token (GL2, `docs/plans/ui-gaps.md` in eolent-react).

Failures keep the Playwright traces, screenshots and the host's and web server's logs in `$EOLENT_BROWSER_RESULTS` (CI uploads that folder). The job that runs it is `web` of eolent-react (it has the kit); eolent-dotnet's own CI job `web project (generated screens against the kit)` runs the same script without the browser when the generator changes, from a checkout of eolent-react with the read token `EOLENT_REACT_READ_TOKEN` (without the secret it warns and is not a gate, like the eolent-react job without `EOLENT_DOTNET_READ_TOKEN`): that repository starts the reference provider before the script and passes `--browser` (the follow-up pull request there, eolent-react `ci/web-browser`; until it is merged the proof runs only when someone passes the flag).

It does not test the second entity (the generated unit tests do), tenants other than Acme (`check-reference-idp-e2e.sh` does), token refresh or sign-out (GL2), or a deployed web project (GL4).

## Order of work (one pull request each, merged before the next)

1. This plan.
2. eolent-react: the kit changes above (`Fields` types, the number helpers).
3. GL1a: the `--openapi` option of the template host, the `eolent-web` template, `eolent new --web`, `eolent web add|sync`, and `build/check-web-template.sh` (generate, install the kit tarballs, sync, type-check, build, with no screens yet).
4. GL1b: the generator (`entity add --ui`, `module add --ui`) and its approved-text tests; no CI job beyond the unit tests.
5. GL1c: the CI proof (`check-web-template.sh` gains the module and the two entities, the generated tests, a `guid` field that names the first entity), documentation (template `AGENTS.md`, `eolent --help`, the MCP server's `add_entity` gains `ui`).
6. GL1d (separate item, after the above): the browser test, then the line `--browser` and the reference provider's start in eolent-react's job `web`.

## Open choices (decided here, change by editing this file)

- **`eolent new --web` is opt-in now.** A web project needs node and the kit packages, which are not on npm until GL3, so every application would otherwise get a `web/` folder that cannot install. When GL3 has published the packages, a small follow-up flips the default (`--web false` opts out); until then `eolent web add` (GL1a) adds the project to an existing application and creates `web/` from the template, so an application made earlier is upgraded with one command and loses nothing. The template CI (`check-web-template.sh`) needs node and the pinned kit tarballs; the existing template jobs are unchanged.
- **A separate `web/` project, not generated into the .NET host.** The hosts serve only the API (spec); the web project is deployed on its own (GL4 covers a static host).
- **npm, not pnpm, in the generated project** (a developer has npm; the kit's own repository uses pnpm). The kit packages are plain tarballs, so both work.
- **No generic runtime admin** (Q4); the descriptor is the entity definition at generation time, and the page is ordinary code.
- **Czech texts** for everything the generator knows: the fixed words (new, save, cancel, search), the states and the sentences, with *záznam* where the entity's own name would need Czech grammar. The entity's own words (the title, the menu entry, the field labels) stay English in the `cs` block, and a comment there says so; an application translates them by editing `<entity>.messages.ts`.
- **Reference fields** (`ticket:guid`) are plain text boxes in this item (GL1b and GL1c). A picker (like `EntityPicker`) is out of GL1 and becomes its own item once a generated page can offer it; the `guid` mapping stays text until then. The GL1c proof still has the second entity name the first (`ticket:guid:required`) so the field exists.

## What this does not do

- Screens for the platform modules (tenants, users and roles, audit): R7 to R11.
- Workflows, dashboards, charts, import and export.
- A design tool: the look is the kit's theme (`theme.css`); a developer restyles by editing the page or the tokens.

## Addendum 2026-11-28: the remove action (`--delete` with `--ui`)

The RealWorld build wrote the Remove button of its screens by hand (a list and a detail of two entities, gated by a permission other than `Delete`, with a question first). `entity add <Entity> --delete --ui` now writes it: a **Remove** button at the foot of the entity's detail, shown only to a caller who holds the permission that gates the `DELETE` operation, with the kit's destructive question (`useAsk`), the version that was read sent as `If-Match`, the stale notice when the record changed meanwhile (`412`), a "Removed" toast, and the detail closing and the list reloading after a success. Its texts are in `<entity>.messages.ts` (English; the Czech words "Odstranit" and "Odstraněno"), and its tests are in `<entity>.test.tsx` (the request and its `If-Match`, the question before it, and no button without the permission). Without `--delete` the generated files are what they were, byte for byte.

**Which permission:** `--delete-permission <Name>` (one word, not `Read`, `Create` or `Update`; it needs `--delete`) names another permission of the entity's group: the operation's gate, its manifest row and the screen's `removePermission` constant all use it, so they cannot drift apart when generated (`Moderate` gives `<Module>.<Plural>.Moderate`). An application may deliberately make the button and the operation differ (the operation open to a member for its own rows, the button for the moderators): that is a hand edit of the one constant at the top of the page, which carries a comment saying so, and it is the one place where the two are made to differ.

Not done here: a remove action on the list rows (the detail is where the record's version is read), and an "owned by the caller" rule.

## Addendum 2026-11-28: entities without a native create or update (`--no-create`, `--no-update`)

The RealWorld build had an entity whose rows are made by registration (no native create) and one that is never edited (no native update). The generator wrote both operations anyway, and removing them by hand meant deleting two endpoints and their permissions and manifest rows, a form, a menu entry that named a permission that no longer existed, and three generated tests. `entity add <Entity> --no-create` and `--no-update` leave the operation out **in the backend and in the screens together**:

- **Backend:** no `POST` (or no `PATCH`) endpoint and its handler (and for an update the patch helpers and the `System.Text.Json` using that only they need), no `Create` (or `Update`) permission and manifest row (the manifest operations come from the endpoints, so they follow). The **service keeps `CreateAsync` and `UpdateAsync`** (and the `Create` and `Update` records and their validators): the application's own code calls them (registration makes an account through the service), and the generated tests of the service use them.
- **Screens (`--ui`):** without a create, no "New" button, create dialog, form, `Idempotency-Key` handling, "+ Create" entry in the module's menu, `Create` permission in the page or its test, and no `new` or `create` text. Without an update, the detail is a read-only view of the record (`<Entity>View`, the same fields, disabled), with no save button, no unsaved-changes guard, no `PATCH` and no `save` text. With neither, the page imports only what it uses (the web project's checks reject an unused import), and the page's test has only the list (and the remove tests with `--delete`).
- The list and the detail (read) are always generated, and `--delete` works with either option.
- A test of the command line checks that each option leaves out what it names and nothing the other operations need, that the blank lines of the output have no defect that the complete output does not have, and the CI check of the web project generates five entities (all operations; all operations with a remove action; no create; no update with a remove action; only a read and a remove action), type-checks, tests and builds them against the kit packages and builds the host.

Not done: a screen for an entity that has a native create but that the create form cannot fill (a reference picker, a rule of the application); an "owned by the caller" rule.

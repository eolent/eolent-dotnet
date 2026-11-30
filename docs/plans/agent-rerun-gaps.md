# Plan: the gaps an agent hit again when it built an application a second time

Status: plan, nothing built (2026-11-29). Phases 1 to 4 are each their own pull request; phase 5 needs a design before any code. The web-kit items of phase 4 are built in eolent-react, the rest in this repository.

## Problem

An agent built a complete application (an API with its own tokens, an admin web project, a public site, a Compose deployment, and an independent test suite as the oracle) from an empty folder three times, then, after the gaps of the first three runs were closed (`agent-web-gaps.md` in eolent-react, `own-token-host.md`, `cli-entity-add.md`), three more times. Each run wrote down every place where Eolent's generators, command line, templates or documents were not enough. The second three runs cost the same as the first three, within the noise (mean 25.00 against 26.75 USD, 63 against 62 minutes, 222 against 229 turns), and wrote 20 to 23 findings each against 14 to 26. The web sign-in left the list; other items took its place, and most of them are the same in several runs. This plan is about those.

**How the items were chosen.** An item is in this plan when at least two of the three second runs wrote it down, or when it is the single most expensive item of a run. Items found in one run only are listed at the end, with the reason they are not here.

**How the minutes are used.** Each finding carries the agent's guess of the minutes it cost. The guesses of one run add up to 160 to 220 minutes in runs that lasted 59 to 67: they overlap and overstate, so they only rank the items against each other. This plan does not promise a saving in minutes or in cost. Its measure is the number of findings of the list below that the next three runs still write (target: none), and the number of hand edits of generated files.

## The items

"Runs" is how many of the three second runs wrote the item.

| # | Gap | Runs | Phase |
|---|---|---|---|
| 1 | `eolent new` and the MCP `new_application` can only create a subfolder, not the application in the current folder | 3 | 1 |
| 2 | `module add` has none of `--delete`, `--delete-permission`, `--no-create`, `--no-update` for its first entity | 2 | 1 |
| 3 | Screens cannot be generated for an entity that exists (`entity add --ui` refuses it because the files of the backend differ after hand edits) | 3 | 1 |
| 4 | `--delete-permission` sets the permission of the operation and of the Remove button together; an application may want them to differ | 3 | 1 |
| 5 | No unbounded `text` field type (a string is at most 4000) | 3 | 1 |
| 6 | An update that retries on conflict instead of requiring `If-Match` cannot be generated | 3 | 1 |
| 7 | `services.Configure<TenancyOptions>` compiles and silently does nothing; `TenancyOptions` is not an `IOptions<>` (the same for the authorization options) | 2 | 2 |
| 8 | `auditReads` is described in the spec, the schema and the search, and a host that sets it refuses to start; `IAuditTrail.RecordAction`'s parameters are not documented | 3 | 2 |
| 9 | The manifest's `errors` and `localization` blocks have no example, the schema is not found by the documentation search, and the first wrong guess gets an error that does not say where the key belongs | 3 | 2 |
| 10 | The types of the platform modules an application calls (`TenantProvisioner`, the tenants and audit bootstrap options, the permissions of their operations) are not in the API reference or the documentation search; `get_manifest` shows only the application's own modules | 2 | 2 |
| 11 | A host with its own tokens has no generated helper for the conformance suite: a second tenant, principals with the right permissions, tokens, and a wait for the tenant directory's cache (10 s) | 3 | 3 |
| 12 | The Compose kit assumes one public service (an application with a public site and an admin needs two addresses) | 2 | 3 |
| 13 | The web template's sign-in has a fixed request and answer shape (`POST /api/v1/login`, flat body, `{ "token" }`); an application whose login differs rewrites `session.ts` and its generated tests | 3 | 4 |
| 14 | The kit's `createPasswordSession` keeps a JSON record under its own key; an application that must keep the bare token under another key writes its own session | 3 | 4 |
| 15 | `createClientFor` reports a network failure as the browser's `TypeError` and a 200 with a body that is not JSON as an `ApiError`; neither is documented | 3 | 4 |

Not in the list because it did not repeat or is not ours: the serializable check-and-change under the retrying execution strategy and the unit of work that cannot be committed again after a unique violation (one run each, phase 5); join entities without native endpoints (two runs, phase 5); the generated service tests that break when a store gains a member (two runs, phase 5); a Markdown renderer in the kit, a recipe for integer ids that names a member that does not exist, `.dockerignore` files for the web project, the licence of a dependency that declares none (one run each, or a third party's). The unique-slug race that the conformance suite provokes is part of phase 5's design.

## Decision

### Phase 1: the command line (items 1 to 6)

All six are in `Eolent.Cli`, its MCP tools (`new_application`, `add_module`, `add_entity`) and `approved/tools.v1.json`, and the tutorial's check that the first line of each usage stays as the hub documents it. One pull request.

- **1. In the current folder.** `eolent new <Name> --here`: the application is made in the working directory, which must be empty apart from hidden files and `.git`; the name is still the argument (it names the projects). Without `--here` nothing changes. The MCP tool gets a `here` field. A test: `--here` in an empty folder writes the same files as the subfolder form, one level up; in a folder with other files it refuses and names the first one.
- **2. `module add` and the operations.** `module add` takes `--delete`, `--delete-permission`, `--no-create`, `--no-update`, with the checks `entity add` has, and passes them to the `EntityDefinition` of the first entity. The module template writes a first entity with a create and an update in its endpoints, manifest and tests; the generator's files replace the entity's files as they do for `--field`, and the manifest rows the template wrote for an operation the entity does not have are removed (the same `ModuleWiring` code `entity add` uses). A test for all eight combinations of create, update and delete, as for `entity add` (#132).
- **3. Screens for an entity that exists.** `entity add <Name> ... --ui-only` writes only the screens: it does not compare or write the backend's files and needs the same `--field` list, so it is also the way to give a web project screens for an entity the application changed by hand. It reuses `AddWebScreens`, which already refuses to overwrite a screen file that differs, and it needs `--module` when there is more than one. Not chosen: reading the fields from the entity's source (a parser for hand-edited code). The command says in its report that the screens follow the fields it was given, not the source.
- **4. Two permissions.** `--remove-permission <Name>` sets the permission that gates the Remove button and is the delete permission by default; `--delete-permission` keeps gating the operation. Both are checked as `--delete-permission` is. The generated `removePermission` constant already exists.
- **5. `text`.** A field type `text` (`--field body:text:required`): no length, a `text` column on PostgreSQL and `nvarchar(max)` on SQL Server, no maximum in the validators, a textarea in the screens, and not usable as the field that names a row. `EntityGenerator`, `WebEntityGenerator` and the migration check learn it. Open: whether the data layer's model conventions already map an unbounded string; the first commit of the pull request finds out and the pull request adjusts this paragraph.
- **6. An update that retries.** `--update retries` (default `precondition`, today's behaviour): the generated native update has no `RequiresIfMatch()` and runs through `ConflictRetry` (`RetriesOnConflict()` on the endpoint), and the generated tests and screens do not send `If-Match`. The kernel forbids both on one endpoint, so the option chooses one. It is not offered with `--no-update`. The reference documents that the conformance suite's concurrency group needs the precondition and how a fixture file switches the group off for a resource that retries.

### Phase 2: the kernel's options and the documents (items 7 to 10)

One pull request, mostly documents; the one code change is item 7.

- **7. Options that agree.** `AddEolentTenancy(configure)` and `AddEolentAuthorization(configure)` register their options with the options pattern (`AddOptions<T>().Configure(...)`) and register the plain options object as a singleton that forwards to `IOptions<T>.Value`, so that the delegate, `services.Configure<T>` before or after, and `IOptions<T>` all give one object. The "called once" check stays. Tests: `Configure<TenancyOptions>` after the call is seen by the resolution; `IOptions<TenancyOptions>` and `TenancyOptions` are one value; a second call still throws. The template's `Program.cs` shows `AddEolentTenancy(o => o.FixedTenantId = ...)` in a comment for a one-tenant application.
- **8. `auditReads`.** The decision is to say what is true and show the way, not to build audited reads now: the spec, the schema's description and the documentation search say that a host of this version refuses `auditReads`, and the module guide has the recipe the agents arrived at (`IAuditTrail.RecordAction` in the read's use case, committed before answering) with a test-sized example. The `<param>` entries of `IAuditTrail.RecordAction` are written. Open question for the user: build `auditReads` instead? It is a kernel feature (an audit entry per read of an entity the manifest marks), larger than this plan.
- **9. Errors and localization.** The module guide gets one complete example a person can copy: a module error code with its status, the `errors` and `localization` blocks, `i18n/en.json` and `i18n/cs.json`, the `EmbeddedResource` line with its `LogicalName`, and the code that throws it. The manifest schema becomes a document the documentation search finds (as the kit READMEs are since #130). The loader's message for a misplaced key names the object it expected the key in.
- **10. The platform modules.** The documentation build takes the XML documentation of the tenants, audit and identity packages into the index (the way the kit READMEs are taken), and `get_manifest` and `list_operations` take `--platform` to include the operations and permissions of the platform modules the host has (`Audit.AuditLogs.Read`, `Tenants.Tenants.Switch`).

### Phase 3: the host with its own tokens, deployed and tested (items 11 and 12)

One pull request, in the `eolent-saas` template (the `--auth own` variant), and its checks.

- **11. The conformance helper.** The template gets what the guide only describes: `dev/conformance.sh` and a development-only command of the host (`--conformance-setup`) that creates the second tenant with `TenantProvisioner.EnsureAsync`, waits until the tenant directory knows it (the cache is 10 s; the script polls the host, it does not sleep), and prints the fixtures file's tenant ids and the tokens of the principals it was given. The principals' grants are the part that needs a decision: `OwnGrantStore` grants nothing, and the suite needs principals with named permissions (the audit read, the tenant switch). Proposal: a development-only grant source that reads `Grants:<subject>` (a list of permission names) from configuration and is registered only in Development, so a conformance run gives its principals permissions without a table of accounts; the application's own store answers for everything else. Open question: whether that source belongs in the template or in `Eolent.Kernel.AspNetCore` next to `EolentDevelopmentTokens`. A test in `build/check-own-tokens.sh`: a generated host, set up, passes the conformance suite's tenant and permission groups.
- **12. Two public addresses.** Documents only: `DEPLOYMENT.md` and the guide show how to add a second site to the Caddyfile and a second service to `compose.yaml` for an application with a public site and an admin, and say that the profile chooses the kit's one web project, not the number of sites. No generator: what a second site is differs too much between applications.

### Phase 4: the web template and the kit (items 13 to 15)

Two pull requests: the template in this repository, the kit in eolent-react; the template change comes second.

- **13. The login in one file.** The `eolent-web` template's own variant moves the three things an application may change (the path, the request body made from the credentials, the reading of the answer) into `src/login.ts`; `src/session.ts` uses them and is not edited by an application. The generated tests of the session use the default `login.ts`; the application's replacement carries its own tests. The default stays `POST /api/v1/login`, `{ email, password }`, `{ token }`. The web check builds the variant with a replaced `login.ts` to prove the session and its tests do not need an edit.
- **14. A way to keep the token.** `createPasswordSession` of `@eolent/core/password` gets a `codec` option (`encode(session): string`, `decode(text): StoredSession | undefined`) used with `storage` and `storageKey`, so that a session can be kept as the bare token under an application's key (and be read back by decoding the token's claims). The default is today's JSON record. Tests for a codec that rejects, one that throws, and one whose stored value outlives the token's `exp`.
- **15. The client's failures.** The README of `@eolent/api-client` states what `createClientFor` throws for a network failure (the browser's `TypeError`) and for a 200 whose body is not JSON (`ApiError` with status 200), and the package exports `isNetworkFailure(error)` so an application need not test for `TypeError`. The behaviour does not change (that would break callers); the README coverage test already requires the new export to be listed.

### Phase 5: needs a design first (not built from this plan)

These are real but did not repeat enough to build from one run's description, or need a decision about the kernel: an atomic check-and-change that works under the retrying execution strategy (the agent's attempt failed at run time with a message that names the strategy; the likely shape is a kernel helper that runs a serializable unit and retries it as `ConflictRetry` does); a unit of work that can be started again after a unique violation (the slug race of two requests that create the same title is the example, and the conformance suite provokes it on purpose); a join entity option (no native endpoints, not versioned); generated tests of the services that survive a store gaining a member. Each gets its own plan document when it is next.

## Order and acceptance

Phase 1, then 3, then 2 and 4, then a rerun: items 11 and the conformance helper were the most expensive single finding of the second runs, but the phase 1 items hit every run and are mechanical, so they go first and their pull request is small enough to merge in a day. Each pull request has the checks of the item it adds (the CLI tests, `build/check-templates-external.sh`, `build/check-own-tokens.sh`, `build/check-web-template.sh` for both variants, `build/check-compose.sh`), and the documents the agent reads (`AGENTS.md` of the templates, the tool descriptions, `approved/tools.v1.json`) say the new option where an agent would look for it.

**Acceptance of the plan as a whole:** three more full runs of the same brief against the result. The runs are judged by the list above (every item that a run still writes down is a defect of the plan or of the change) and by the number of hand edits of generated files, not by cost or minutes: the earlier rerun showed that three runs cannot tell a change of about 5 % from noise.

## Open questions

1. `auditReads`: document the way that works (this plan) or build audited reads (a kernel feature)?
2. The grant source for conformance principals: in the template, or in the kernel's ASP.NET Core package?
3. `--update retries`: should `retries` become the default for an entity that is edited by its owner only? (Not decided here; the default stays what it is.)
4. `text`: whether the data layer already maps an unbounded string (the first commit of the phase 1 pull request finds out).

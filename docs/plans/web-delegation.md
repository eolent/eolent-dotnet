# Plan: the web commands run `@eolent/web` (D-W)

Status: proposed 2026-12-04. Phase D-W of the Kotlin tooling work: the maintainer decided on 2026-12-03 that one web generator, `@eolent/web`, serves both command lines, and that this repository delegates to it after the release that first publishes it (0.2.0-alpha.5). Follows `docs/plans/entity-add-ui.md` (GL1), whose generator this plan replaces.

## Why

Since 0.2.0-alpha.5 there are two generators of the same screens and web project: the C# one in this repository (`WebEntityGenerator`, `WebTemplates/*.txt`, the `eolent-web` template) and `@eolent/web` in eolent-react, which the Kotlin command line runs. eolent-react's golden test (`packages/web/src/golden.test.ts`) holds `@eolent/web` byte for byte to what this command line wrote at 0.2.0-alpha.4, but nothing holds this command line to `@eolent/web` after that. A fix in one generator does not reach the other: #200 (the password sign-in) had to be made twice. One generator ends that.

## What changes

1. **The tool.** A `WebTool` in `Eolent.Cli` runs `npx --yes @eolent/web@<version> <command> ...` in the application's root with `--json`, and reads its report into the session's steps. `<version>` is the application's `EolentVersion` (`Directory.Packages.props`): the kit packages its web project installs carry the same version, and `@eolent/web` is released with them. The variable `EOLENT_WEB_PACKAGE` names a packed `@eolent/web` tarball to run instead (CI, and a version not on npm yet), as on Kotlin. Before anything is written, the command checks that `node --version` is 22.18 or later and that `npx` answers; otherwise it stops with the message the Kotlin command line gives.
2. **The entity definition.** `entity add` (and `module add` for its first entity) writes `src/<Prefix>.<Module>/entities/<Entity>.json`, the definition `@eolent/web` reads (`definition.schema.json` of that package), with or without `--ui`, so screens can be added later. .NET's names, as the golden test fixes them: `apiPath` the plural in lower case, `idParam` the entity in lower case plus `Id`, `operationPrefix` the module's camel-case name plus the plural; `create`, `update`, `delete` and `deletePermission` from the entity's operations; `references` from the referenced entity's definition (its `apiPath`, `idParam` and naming field). For an entity made before definitions existed, the referenced entity's names come from its module's manifest and the naming rule, as `ReferenceTarget` reads them today; with `--ui` a missing target stops the command before anything is written.
3. **`--ui`** on `entity add` and `module add` runs `screens --definition <file> --web web` after the backend files are planned, in the same all-or-nothing step: a missing web project or an old Node stops the command before anything is written. `@eolent/web` writes the screens, the module's `index.ts` and the registration in `src/modules/index.ts`, and never overwrites a file.
4. **`web add`** runs `add --name <Name> --eolent-version <version> --api-url <host's development address> --auth oidc|own`, with `own` when the host issues its own tokens (the check `HostIssuesOwnTokens` stays). **`eolent new --web`** calls `web add` after the template. **`web sync`** writes the host's description with `--openapi` (as today) and runs `sync --openapi <file>`.
5. **Removed**, in the second build PR: `WebEntityGenerator.cs`, `WebEntityGenerator.Remove.cs`, `WebTemplates/`, the `eolent-web` template (so `Eolent.Templates` no longer installs `dotnet new eolent-web`), the reading of web pages in `ReferenceTarget`, and the tests of the C# generator (`WebEntityTests`). The MCP tools keep their names and inputs (`ui`, `add_web_project`, `sync_web_client`): only what runs behind them changes.
6. **CI.** The job **web project (generated screens against the kit)** already packs eolent-react's packages; it also passes the packed `@eolent/web` as `EOLENT_WEB_PACKAGE`, so a change on either side is checked against the other. `build/check-web-template.sh` no longer installs the `eolent-web` template. The browser proof (`build/web-browser`) is unchanged: it tests the result, not the generator.
7. **Documents.** The tutorial, getting started, `templates/README.md`, the application's `AGENTS.md` and `src/Eolent.Cli/README.md`: Node 22.18 or later for the web commands, `eolent web add` instead of `dotnet new eolent-web`, the definition files. The CHANGELOG of the release says that `dotnet new eolent-web` is gone and what replaces it.

## Order

| PR | What | Done when |
|---|---|---|
| D-W0 | This plan | Merged |
| D-W1 | Items 1 to 4 and 6: the tool, the definitions, `--ui`, `web add`, `new --web`, `web sync` run `@eolent/web`; the C# generator is still in the code but no command calls it | CI's web job passes with the packed `@eolent/web`; `Eolent.Cli.Tests` cover the definition (names, operations, references, a missing target) and the delegation (the arguments, the Node check, a failed report) with a fake runner |
| D-W2 | Item 5: the C# generator and the `eolent-web` template removed; item 7 | No C# screen generator left; the template check and the tutorial check pass without `eolent-web` |

D-W1 and D-W2 are separate so that D-W1's CI compares the new path while the old code is still there to read; D-W2 only deletes and documents.

## What stays the same for a user

The commands, their options and the MCP tools. The files a web project gets: `@eolent/web` writes what this command line wrote at 0.2.0-alpha.4 (the golden test), plus the changes made to `@eolent/web` since, which this command line did not have. What is new: Node 22.18 or later and `npx` for the web commands (the web project already needs Node and `npm install`), network access to npmjs.com the first time a version runs, and one file per entity under `entities/`.

## Risks

- **Release order.** `Eolent.Cli` of a version runs `@eolent/web` of the same version, so eolent-react releases first (as for 0.2.0-alpha.5). Between releases a development build runs with `EOLENT_WEB_PACKAGE`, and CI does so always.
- **A difference the golden test does not see.** The golden test covers four entities and both sign-ins. D-W1's CI generates and builds a web project with screens through the new path, and the browser proof runs on it.
- **Applications made before.** Their web projects keep working: nothing in them changes. Screens for their existing entities come from `entity add <Entity> ... --ui` again once the entity has a definition (the command writes it; files that exist and are the same are skipped).

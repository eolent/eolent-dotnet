# Plan: the kernel's API reference in the agent surface

Status: implemented 2026-11-28. Closes [#113](https://github.com/eolent/eolent-dotnet/issues/113). A change to the CLI (`Eolent.Cli`, the MCP server's `search_docs` / `read_doc`) and to the templates' `AGENTS.md` and `llms.txt`.

## Problem

An agent that built the RealWorld application ("Conduit") on Eolent, using only the agent surface, lost about 45 minutes on this, the most of any finding of that build, because the agent could not learn the kernel's .NET API. The brief names `IGrantStore`, `MapEolentAccess`, `FixedTenantId`, `ConflictRetry` and `RetriesOnConflict`; `search_docs` returned nothing for any of them.

What the check of this plan found, which corrects the issue's first account:

- The packages **do** document these types. Every `Eolent.Kernel*` package ships its XML documentation beside the assembly (`lib/net10.0/Eolent.Kernel.Data.xml` has `T:Eolent.Kernel.Data.ConflictRetry` and its members; `IGrantStore`, `ConcurrencyConflictException`, `MapEolentAccess`, `EolentPreconditions.RetriesOnConflict` and `TenancyOptions.FixedTenantId` are there too). The source projects build with CS1591 as an error, so a public type without a summary cannot be merged (one audited exception: `Eolent.Kernel/Manifests/ModuleManifest.cs`, whose members mirror `module.schema.json`; none of the types named here is in it). The gap is not missing text.
- **Nothing in the agent surface points to that text.** `search_docs` indexes only the application's `AGENTS.md`, `llms.txt` and `README.md` files and the packaged snapshot of the hub (`eolent/eolent`), which is language-neutral and names none of these types. The application's guides do not say that XML documentation exists, or where. An agent that does not already think of `~/.nuget/packages/eolent.*/lib/net10.0/*.xml` has no way to find it, and the first time it looks for a type it concludes that the type does not exist (here it wrote its own `ConflictRetry`).

## Decision

1. **The CLI ships an API reference of the kernel packages.** The build of `Eolent.Cli` copies the XML documentation of `Eolent.Kernel`, `Eolent.Kernel.AspNetCore`, `Eolent.Kernel.Data`, `Eolent.Kernel.Data.PostgreSql`, `Eolent.Kernel.Data.SqlServer`, `Eolent.Kernel.Validation`, `Eolent.Kernel.Testing` and `Eolent.Architecture` into the tool under `docs/api/`. A project reference would order the build, but the architecture tests forbid the CLI to reference these projects (it would carry the SQL Server package's licence exceptions and the test token issuer), so a target of `Eolent.Cli.csproj` builds them with the `MSBuild` task (not when `NoBuild` is set, as in `dotnet pack --no-build`) and adds the `.xml` beside each dll as a file of the tool; no assembly is referenced and none becomes a dependency. The reference is of the version of the tool that is installed: it is built from the same commit as the tool. The hub snapshot is another source with its own pin (`build/hub-ref.txt`); the two are not the same version of anything, and the plan does not claim they are.
2. **`DocIndex` turns it into documents.** At index time each XML file becomes one Markdown document in memory, `eolent-docs/api/<Assembly>.md`: a `##` section per public type (heading `ConflictRetry` plus the namespace in the text) with its summary, remarks and the signatures of its members with their summaries. `search_docs` ranks them like any other section (the heading counts three times, so a query for `ConflictRetry` finds that section first) and `read_doc` returns a document or one section. Signatures come from the documentation ids (`M:Eolent.Kernel.Data.ConflictRetry.RunAsync``1(...)` is shown as the member name with its parameter types), as written in the XML; no reflection and no assembly loading.
3. **The "no snapshot" note is about the hub only.** It says "no snapshot of the Eolent documents" when the hub's documents are missing; the API reference does not count as a snapshot, and the note does not claim that the kernel is undocumented.
4. **The guides say where to look.** The template's `AGENTS.md` and `llms.txt` get one sentence each: for the kernel's types use `search_docs` (type names such as `IGrantStore` work), and the XML documentation is also in `~/.nuget/packages/eolent.<name>/<version>/lib/*/`.

Not done here: a reference for the module packages (`Eolent.Tenants`, `Eolent.Audit`, ...): their guides serve the same purpose and the module's own `AGENTS.md` is already indexed. The same mechanism extends to them by adding their projects to the list.

## Tests

- `McpTests`: `search_docs` for each of `IGrantStore`, `MapEolentAccess`, `FixedTenantId`, `ConflictRetry` and `RetriesOnConflict` returns a result in `eolent-docs/api/`, first for the type's own name; `read_doc` with the heading returns the summary and a member; the answer has no "no snapshot" note when only the API reference is present.
- A test of the index on a small XML file (a type, a generic method, an inherited-doc member without summary, a type with `<see cref>` and `<c>` markup rendered as text).
- The package check (`build/check-package*`) fails when the CLI package has no `docs/api/*.xml` file, so the reference cannot silently go missing at release.

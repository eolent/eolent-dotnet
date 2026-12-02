# Layer rules

One file per layer of a module (ADR 0004): `Domain/BannedSymbols.txt`, `Contracts/`, `Application/`, `Infrastructure/` and `Api/` (the analyzer only reads files named `BannedSymbols.txt`, hence a folder per layer). Each line is a namespace that code in that layer must not use, written as the banned-API analyzer reads it (`N:Namespace`; `#` starts a comment).

The same files are enforced three ways, so there is one list to maintain:

1. **Compile time**: `Directory.Build.targets` hands the file of a project's layer to `Microsoft.CodeAnalysis.BannedApiAnalyzers`, so the build (and the IDE) rejects code that names a banned namespace. The analyzer sees a namespace only where it is written out, not every use of a type from it, so it is a fast first line and the compiled-type check below is the one that catches the rest.
2. **Project files**: the architecture tests fail when a layer project references a package or framework whose id starts with a banned namespace.
3. **Compiled types**: the architecture tests (`TypeRules`, which reads the assembly metadata) fail when a type in a layer assembly depends on a banned namespace, which also catches a reference that came in through a project reference.

These files are also packed into the `Eolent.Architecture` package, so applications that install it are held to the same rules.

A rule changes by a pull request that edits the file and says why. A module that needs an exception needs an ADR first.

A line other than `N:` (a single type, method, field, property or event: `T:`, `M:`, `F:`, `P:`, `E:`) is enforced by the compiler's analyzer only; the architecture tests read the `N:` lines.

The `IgnoreQueryFilters` ban applies to `*.Infrastructure` projects, where module data access lives. Code outside the layer projects (`Eolent.Kernel.Data`, which owns the filter, and host code) is covered by code review, not by this rule.

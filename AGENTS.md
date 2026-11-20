# AGENTS.md

Guidance for AI coding agents (and humans) working in this repository.

## What this repository is

The C# reference implementation of Eolent. The specification, the conformance suite and the architecture decisions live in the hub, [eolent/eolent](https://github.com/eolent/eolent). When this code and the specification disagree, the specification wins, and the fix is a pull request in one of the two repositories, not a silent difference.

## Layout

```
Eolent.sln
global.json                 SDK version (rolls forward to the latest feature band)
Directory.Build.props       shared settings, analyzers, package metadata, the one lockstep version
Directory.Packages.props    central package management: every dependency version, only here
allowed-licenses.json       licences ADR 0005 allows; used by the CI licence scan
.config/dotnet-tools.json   pinned tools (the licence scanner)
src/                        packages; one folder per project, folder name = project name = package id
tests/                      test projects; Eolent.X.Tests tests Eolent.X
```

Module projects follow ADR 0004 and are always named the same way. A module `identity` is five projects:

```
src/Eolent.Identity/Eolent.Identity.Domain/
src/Eolent.Identity/Eolent.Identity.Application/
src/Eolent.Identity/Eolent.Identity.Contracts/
src/Eolent.Identity/Eolent.Identity.Infrastructure/
src/Eolent.Identity/Eolent.Identity.Api/
```

`Eolent.Identity` is the package that references the layers. Dependencies point inward: `Api` and `Infrastructure` use `Application`, `Application` uses `Domain` and `Contracts`, `Domain` uses nothing of the others. Architecture tests enforce this once plan item D3 lands. The kernel, `Eolent.Kernel`, is a single project directly under `src/`.

Until the module folders exist, the layout test in `tests/Eolent.Kernel.Tests` checks that every `src` project is named `Eolent.*` and lives in a folder of the same name.

## Rules

1. Warnings are errors. Do not suppress an analyzer to make the build pass; fix the code, or discuss a change in `.editorconfig` in its own pull request.
2. Target `net10.0`. One version number for all packages (`Version` in `Directory.Build.props`), SemVer, prerelease tags `-alpha.N`, `-beta.N`, `-rc.N` (ADR 0004).
3. A new NuGet dependency must be permissive (Apache-2.0, MIT, BSD or similar, ADR 0005). Add its version to `Directory.Packages.props` only, never in a project file. The `licences` check in CI fails on a licence that is not in `allowed-licenses.json`; do not add a licence there without a decision in the hub.
4. Third-party types stay out of public module contracts where a thin abstraction is practical (ADR 0005, rule 3).
5. Sign off every commit (`git commit -s`); the DCO check rejects unsigned commits.
6. Never commit secrets, credentials, tokens or personal data.
7. Keep pull requests small and tied to one plan item.

## Checks before proposing a change

```bash
dotnet build            # warnings are errors
dotnet test
dotnet tool restore && dotnet restore && dotnet nuget-license -i Eolent.sln -t -a allowed-licenses.json -mapping license-url-mappings.json -o Table
```

CI runs the same three on every pull request (`build`, `licences`, and `DCO sign-off`).

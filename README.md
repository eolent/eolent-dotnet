# eolent-dotnet

The C# reference implementation of [Eolent](https://github.com/eolent/eolent), an open-source modular application framework. The contract it implements (module manifest, API conventions, tenancy, permissions, audit, events, localization) lives in the hub repository, with the conformance suite that checks any backend against it.

> **Status:** bootstrap. The solution layout and CI exist; the kernel and the modules are built in the order of the project plan (the kernel first).

## Build

You need the .NET SDK named in [global.json](global.json).

```bash
dotnet build
dotnet test
```

Warnings are errors. The build runs the .NET analyzers at the recommended level and the code style rules in `.editorconfig`.

## Try it

[Getting started](docs/getting-started.md) takes you from an empty folder to an application you can sign in to, and the [tutorial](docs/tutorial-ticket-tracker.md) builds a multi-tenant ticket tracker on it. CI runs the commands of both (`build/check-tutorial.sh`).

## Layout

See [AGENTS.md](AGENTS.md). In short: `src/` holds the packages, `tests/` the test projects, and every module follows the same folder and project names ([ADR 0004](https://github.com/eolent/eolent/blob/main/docs/adr/0004-naming-and-versioning-conventions.md)).

## Releasing

The packages are packed, checked and described by a software bill of materials on every version tag; publishing is guarded and off. See [docs/releasing.md](docs/releasing.md).

## Licence

Apache-2.0, see [LICENSE](LICENSE). Contributions are signed off under the Developer Certificate of Origin ([CONTRIBUTING.md](CONTRIBUTING.md)).

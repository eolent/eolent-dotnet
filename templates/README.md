# Eolent.Templates

`dotnet new` templates for [Eolent](https://github.com/eolent/eolent), the open-source modular framework for multi-tenant business applications.

```bash
dotnet new install Eolent.Templates
```

## eolent-module

A module of the Eolent repository (ADR 0004 layout): the five layer projects, the package that references them, a manifest, one tenant-scoped entity with create, read, list and change operations, a lookup for other modules, a test project, and an `AGENTS.md` and `llms.txt` for the module. Run it from the root of a clone of [eolent-dotnet](https://github.com/eolent/eolent-dotnet):

```bash
dotnet new eolent-module -n Parties --entity Company --plural Companies
dotnet restore
dotnet test tests/Eolent.Parties.Tests
```

| Option | Meaning |
|---|---|
| `-n` | The module name, one PascalCase word. It becomes `Eolent.<name>` and the manifest name in lower case |
| `--entity` | The first entity, PascalCase and singular |
| `--plural` | Its plural, PascalCase: used in permission names, operation ids and the route |

The new projects are added to `Eolent.sln`. Run `dotnet restore` once afterwards and commit the new `packages.lock.json` files: the repository restores in locked mode. Outside the Eolent repository the template does not work yet, because the layer rules and the project references it uses live there.

Licence: Apache-2.0.

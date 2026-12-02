# Plan: two gaps the agent dry runs found in the command line

Status: proposed 2026-12-02. Found by the agent dry runs of the Claude Code plugin (eolent-claude-plugin, strategy `CLAUDE-CODE-PLUGIN-PLAN.md`, dry runs 1 to 3 on `0.2.0-alpha.1` and `0.2.0-alpha.2`). Each one made the plugin's skills carry a work-around; this plan removes the cause, so the next release lets the skills drop them.

## 1. `migrations add` on an application that was never restored

**What happens.** On a fresh application (right after `eolent new`), `eolent migrations add Initial` (and the MCP tool `add_migration`, which runs the same code) fails: `dotnet ef` answers "Unable to retrieve project metadata", because the host has no `obj/project.assets.json` yet. In dry run 3 the agent ran `dotnet restore` by itself and retried; the plugin's `start` skill now tells it to (eolent-claude-plugin#5).

**Change.** `migrations add` and `migrations apply` run `dotnet restore <host>` first when the host project has no `obj/project.assets.json`, **or when the host's `.csproj` is newer than that file** (after `module add` or `entity add` wired a new module, the host has a project reference its assets do not list yet), and report it as a step. When the assets file is there and newer than the `.csproj`, nothing changes (no extra restore). The restore runs through the same process runner as every other command, so the MCP server's runner keeps `DOTNET_NUGET_SIGNATURE_VERIFICATION` out of it (#187), and a shell run keeps the shell's setting.

**Tests.** In `CliTests`: a host without `obj/project.assets.json` gets `dotnet restore <host>` before `dotnet ef`; a host whose `.csproj` is newer than its assets file gets it too; a host with a current assets file gets `dotnet ef` only (the existing expectations); a failing restore stops before `dotnet ef` and fails the command.

## 2. `add_entity` has no way to say "this field refers to that entity"

**What happens.** The command line takes `--field ticketId:guid:required:ref=Ticket` (the screens get a picker; `docs/plans/entity-reference-picker.md`), but the MCP tool's field object (`FieldInput`) has no such property. The plugin's `add-module` skill therefore sends a reference field to the shell (`dnx Eolent.Cli@<version> --yes entity add ...`), where the shell's signature setting reaches the restore and, with `0.2.0-alpha.2`, failed on an old package; the skill now asks the user before it runs that command.

**Change.** `FieldInput` gets an optional `reference` (the entity of the same module whose id this guid field holds), written as `:ref=<Entity>` on the command line text. The command line keeps all its checks (a guid field, an entity of the module with screens, one `ref=` per field); the tool adds none of its own. The approved tool list (`tests/Eolent.Cli.Tests/approved/tools.v1.json`) is **extended** with the new optional property, which the contract allows; no name changes.

**Tests.** `FieldInput.ToCommandLineText` writes `:ref=Ticket` after the other options; an `add_entity` call with a reference produces the same command line words as the command line; the approved list is updated with `EOLENT_UPDATE_APPROVED=1` and reviewed.

## Release and the plugin

Both go into `0.2.0-alpha.3` (with #191, the architecture rules without NetArchTest). After it is published, the plugin moves its pin and drops the `dotnet restore` step of `start/dotnet.md` and the shell route and question of `add-module/dotnet.md`, then reruns the agent dry run.

## Out of scope

Other `add_entity` options the command line has and the tool lacks, if any: listed when found, not changed here.

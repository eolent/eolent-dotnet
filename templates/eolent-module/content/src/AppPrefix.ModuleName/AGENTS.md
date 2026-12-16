# AGENTS.md: the ModuleName module

<!-- eolent:generated: the eolent tool writes this block; the 8 KiB budget of this file counts only the text outside it -->
A module of an application on Eolent: five layer projects under `src/AppPrefix.ModuleName/` (ADR 0004) and `tests/AppPrefix.ModuleName.Tests/`; `module.json` in the Api project is the manifest. A module made with `--external true` has the application's prefix, outside the `Eolent.` namespace. Read the root `AGENTS.md` first.

- Add with the tools: `eolent entity add` (`add_entity`), `action add` (`add_action`), `attachments add` (`add_attachments`), `job add` (`add_job`), `client add` (`add_client`), then `migrations add` (`add_migration`).
- Layout, how to add things, the rules that are easy to break, tests: [docs/agents/module-guide.md](docs/agents/module-guide.md).
<!-- eolent:end -->

## What the module is for

Say here, in two sentences, what the module is for and who uses it. Link its PRD and its ERD. **The PRD and the ERD come first; the code follows them.** The module's own rules go below this line.

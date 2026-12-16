# Plan: the application's AGENTS.md within Codex's size limit

Status: proposed 2026-12-10. First step of making a generated application work as well with coding agents other than Claude Code (OpenAI Codex, GitHub Copilot, Cursor) as it does with Claude Code.

## Why

OpenAI Codex reads `AGENTS.md` files from the git root down to the folder a session starts in, one file per folder, and stops at **32 KiB for all of them together** (`project_doc_max_bytes`, default 32,768 bytes; Codex documentation, https://learn.chatgpt.com/docs/agent-configuration/agents-md, read 2026-12-10). Text past the limit is not read, and Codex does not say so. Other agents have no documented limit, but a shorter file is read the same way by all of them.

What `eolent-app` generates today (measured 2026-12-10 on `main` 487f240, template installed from the folder in a separate .NET home):

| Variant | Root `AGENTS.md` | Root + a module's `AGENTS.md` (about 8 KB) |
|---|---|---|
| `--tenancy single --auth oidc` (the default auth) | 30,851 bytes | about 38,900: **over** |
| `--tenancy multi --auth oidc` | 31,174 bytes | about 39,200: **over** |
| `--tenancy single --auth own` | 20,620 bytes | about 28,600: within |
| `--tenancy multi --auth own` | 20,857 bytes | about 28,900: within |

So a Codex session started in a module folder of an OIDC application loses the end of the module's rules, and a session in the root is 2 KB from the limit.

## Budget

- Root `AGENTS.md` at most **22 KiB** (22,528 bytes) in every variant.
- A module's `AGENTS.md` (`eolent-module`) at most **8 KiB** (8,192 bytes).
- Root plus the largest module file at most **30 KiB** (30,720 bytes), which leaves a margin under 32 KiB.

The root limit is tight on purpose: a change that needs more room moves another reference part to `docs/agents/`, it does not raise the limit. After the first moves the largest variant was about 500 bytes under it, which left an application nothing for its own rules (eolent/eolent-dotnet#288), so the generated file has its own ceiling, **18 KiB** (18,432 bytes), which leaves an application at least 4 KiB of the 22: the deployment kit, the web project and running it locally moved to `docs/agents/deployment.md`, `web-project.md` and `run-locally.md` (measured after that move: single/oidc 16,783 bytes, multi/oidc 16,912, single/own 16,087, multi/own 16,328, as the check generates them: the application's name is part of the text). The file says so in "Add a module", and `check-templates-external.sh` fails a template over 18 KiB. The module template does not depend on `--tenancy` or `--auth`, so one generated module measures it for every combination.

## Change

1. **Move reference parts out of the root file** into `docs/agents/` in the generated application. Each place they leave gets one or two lines: what the part covers and the file to read. Which variant gets what:
   - `## A host that issues its own tokens` (how to switch an OIDC application to its own tokens, about 4 KB) → `docs/agents/own-tokens.md`. **`--auth oidc` only**, both tenancies; the `--auth own` variant has its own section on its tokens, which stays in the root.
   - `### Sign in in production` and `### Known gotchas with identity providers` (about 4.5 KB) → `docs/agents/sign-in.md`. **`--auth oidc` only**, both tenancies (the `--auth own` variant has neither section). The pointer that stays in the root names the gotchas in a few words (JWT access tokens, the audience, `tenant_id`, `email_verified`, invitations) and says to read the file before connecting another provider or when a sign-in answers 401, so an agent that changes sign-in code knows the list exists.
   - `## Packages, lock files and the licence list` (about 2 KB) → `docs/agents/packages.md`, **all four variants**, with the rule that is easy to break kept in the root: commit the lock files.
   Measured on the generated applications after the moves (2026-12-10, templates installed from the branch): single/oidc 21,686 bytes, multi/oidc 22,012, single/own 19,054, multi/own 19,292. The own variants lose only the packages section (about 1.6 KB), which is why they shrink less. What stays in the root: layout, the command line and its MCP server, adding a module, the rules, configuration before the host runs, the deployment mode, running it locally, the checks: the order of work and the rules that are easy to break.
2. **`llms.txt`** of the application lists the new documents that its variant has. The MCP server already follows the `.md` links of an application's `llms.txt`, so `search_docs` and `read_doc` find the moved parts without a change to the server.
3. **`"type": "stdio"`** in the `eolent` entry of the template `.mcp.json`. Cursor's documentation lists `type` among the fields of a server (https://docs.grok.com/build/agents-window/mcp, read 2026-12-10); Claude Code, GitHub Copilot and VS Code accept `"type": "stdio"` in their documented `.mcp.json`/`mcp.json` formats. A server that the Eolent plugin and the project both define is shown once by Claude Code when the two start the same command (with the same arguments and, since Claude Code 2.1.152, the same environment; release notes of 2.1.71 and 2.1.152; the official documentation does not state the rule yet, which is why the dry run checks it); `type` is neither, and both stacks' plugin entries are stdio servers, so that is not affected. The agent dry run confirms it on the Claude Code of the day: with the plugin installed, `/mcp` in a generated application lists one `eolent` server. `check-templates-external.sh` checks the exact entry and is updated with it.
4. **A size check** in `build/check-templates-external.sh`, in the loop that generates every `--tenancy` × `--auth` combination: it fails when a root `AGENTS.md` is over 22,528 bytes, the module's `AGENTS.md` of the application made in step 1 of the script is over 8,192 bytes, or root plus module is over 30,720 bytes, and prints the sizes.
5. **Module template** (`eolent-module`; since 2026-12-16 about 1 KiB: a generated block of at most 2 KiB, which `check-templates-external.sh` measures, and the module's own text, which alone counts against the 8 KiB; the reference part moved to the module's `docs/agents/module-guide.md`, hub plan client-of-an-outside-service, decision 10. Before that, 8,010 bytes in the source). The check measures the module the script generates, which is the template with the names filled in, so a template change that grows the file past 8 KiB fails CI. A module guide that a person or an agent extends afterwards is that application's own file: the root's `AGENTS.md` says the budget (8 KiB per module guide, longer parts into the module's `docs/`), so the limit is known where the file is written.

## What could break, and how it is checked

- **A rule an agent relied on moves out of sight.** Only reference parts move; the root keeps a pointer for each. After the change, the Claude Code agent dry run of the Eolent plugin (steps 1 to 8: create, sign in, a module, tenants and access, checks) runs on this stack with templates packed from the branch, before the release that carries it; its sign-in step connects the reference identity provider, so it goes through the moved sign-in part.
- **Codex does not read what the budget assumes.** The size check compares the bytes Codex would read (root plus a module) with the limit; on top of it, one Codex CLI session with the default settings is started in the module folder of a generated OIDC application and asked to quote the last rule of the module's `AGENTS.md` and the pointer to `docs/agents/sign-in.md` in the root. Its answer is recorded in the pull request that makes the change.
- **The plugin's skills quote section names.** `grep` in eolent-claude-plugin for the moved headings before merging; a skill that names one changes with the plugin's next pin.
- **Documents that quote the application's `AGENTS.md`** (the hub's `docs/using-with-coding-agents.md`, `docs/getting-started.md` here): `grep` for the moved headings and fix the references in the same pull request.

## Not in this plan

- Kotlin (eolent-kotlin): its generated `AGENTS.md` is about 11 KB, within the budget. It gets the same `type` and the same size check in its own pull request.
- A command that writes the MCP configuration of other agents (Codex's `.codex/config.toml`, Cursor's `.cursor/mcp.json`) is a separate plan.

# Plan: the application's AGENTS.md within Codex's size limit

Status: proposed 2026-12-10. First step of making a generated application work as well with coding agents other than Claude Code (OpenAI Codex, GitHub Copilot, Cursor) as it does with Claude Code.

## Why

OpenAI Codex reads `AGENTS.md` files from the git root down to the folder a session starts in, one file per folder, and stops at **32 KiB for all of them together** (`project_doc_max_bytes`, default 32,768 bytes; Codex documentation, read 2026-12-10). Text past the limit is not read, and Codex does not say so. Other agents have no documented limit, but a shorter file is read the same way by all of them.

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

## Change

1. **Move reference parts out of the root file** into `docs/agents/` in the generated application. Each place they leave gets one or two lines: what the part covers and the file to read. The moves:
   - `## A host that issues its own tokens` (how to switch an OIDC application to its own tokens, about 4 KB) → `docs/agents/own-tokens.md`, generated only for `--auth oidc` (the `--auth own` variant has its own section, which stays).
   - `### Sign in in production` and `### Known gotchas with identity providers` (about 4.5 KB) → `docs/agents/sign-in.md`.
   - `## Packages, lock files and the licence list` (about 2 KB, all variants) → `docs/agents/packages.md`, with the rule that is easy to break kept in the root: commit the lock files.
   Expected root: about 20 KB for OIDC, about 19 KB for own. What stays in the root: layout, the command line and its MCP server, adding a module, the rules, configuration before the host runs, the deployment mode, running it locally, the checks: the order of work and the rules that are easy to break.
2. **`llms.txt`** of the application lists the new documents. The MCP server's `search_docs` and `read_doc` are not changed: they serve the kernel's reference, not the application's files; the root file names each moved document, and agents read files.
3. **`"type": "stdio"`** in the `eolent` entry of the template `.mcp.json`. Cursor documents `type` as required; Claude Code, Copilot and VS Code accept it. Claude Code merges a plugin's server with the project's only when command and arguments are equal; `type` is neither, so that is not affected. `check-templates-external.sh` checks the exact entry and is updated with it.
4. **A size check** in `build/check-templates-external.sh`, in the loop that generates every `--tenancy` × `--auth` combination: it fails when a root `AGENTS.md` is over 22,528 bytes, the module's `AGENTS.md` of the application made in step 1 of the script is over 8,192 bytes, or root plus module is over 30,720 bytes, and prints the sizes.
5. **Module template** (`eolent-module`, 8,010 bytes in the source): measured by the check; no change planned unless the generated file is over budget.

## What could break, and how it is checked

- **A rule an agent relied on moves out of sight.** Only reference parts move; the root keeps a pointer for each. After the change, the Claude Code agent dry run of the Eolent plugin (steps 1 to 8: create, sign in, a module, tenants and access, checks) runs on this stack with templates packed from the branch, before the release that carries it.
- **The plugin's skills quote section names.** `grep` in eolent-claude-plugin for the moved headings before merging; a skill that names one changes with the plugin's next pin.
- **Documents that quote the application's `AGENTS.md`** (the hub's `docs/using-with-coding-agents.md`, `docs/getting-started.md` here): `grep` for the moved headings and fix the references in the same pull request.

## Not in this plan

- Kotlin (eolent-kotlin): its generated `AGENTS.md` is about 11 KB, within the budget. It gets the same `type` and the same size check in its own pull request.
- A command that writes the MCP configuration of other agents (Codex's `.codex/config.toml`, Cursor's `.cursor/mcp.json`) is a separate plan.

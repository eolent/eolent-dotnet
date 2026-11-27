# Plan: the development-time MCP server (C4)

Status: proposed 2026-11-25. Item C4 of the implementation plan ("MCP server (dev-time): list modules, inspect manifest, scaffold, migrations, search docs", wraps C1 and C2). It also settles the open decision "MCP tool surface" for the development-time server; the run-time tools of an application (D24) are a different thing and stay out of this plan.

## Why

[AI-friendliness](https://github.com/eolent/eolent/blob/main/docs/ai-friendliness.md) promises that a coding agent can build on Eolent without guessing. C1 and C2 give it commands (`eolent new`, `module add`, `entity add`, `migrations add|apply`) with `--json` and `--dry-run`, and every module ships `module.json`, `AGENTS.md` and `llms.txt`. What is missing is the way an agent finds and calls them: today it must know that the CLI exists, shell out, parse reports and search Markdown by hand. An MCP server makes the same things typed tools that an agent client lists on its own, with the arguments checked before anything runs.

## What it is, and what it is not

- A **local, development-time** server over **stdio**, started by the agent client in the folder of an Eolent application (or of the Eolent repository). It acts on that folder with the rights of the developer who started it. There is no network listener.
- It is **not** the run-time agent surface of ADR 0008 (agents acting for a user inside a running application, with approval and audit). Its calls are file and tool operations on a developer machine, and the developer's own review (git diff) is the approval. It still follows rule 3 of that ADR: text it reads from files and documents is data it returns, never an instruction it follows.
- It adds no new behaviour to the CLI: every write tool calls the same `CliApp` code as the command line, in the same process, so a tool and its command cannot disagree.

## Shape

| Decision | Choice | Reason |
|---|---|---|
| Where it lives | `eolent mcp` subcommand of the existing `Eolent.Cli` tool (open question 1) | One install (`dotnet tool install --global Eolent.Cli`), and the tools call `CliApp` directly. |
| Protocol library | the official `ModelContextProtocol` C# SDK, with an ADR 0005 row and the licence job (open question 2) | The protocol moves (versions, capabilities); a hand-written subset would have to follow it. |
| Transport | stdio only; logs to stderr, never stdout | stdout is the protocol. A network server that runs developer commands is a risk with no benefit. |
| Surface | tools only in the first version (open question 5) | Every client supports tools; resources are supported unevenly. |
| Registration | `claude mcp add eolent -- eolent mcp`, and a `.mcp.json` in the `eolent-saas` template | The agent finds it without being told. |

## The tools

Names, parameters and descriptions are a contract: they are written once, kept in an approved file (`tools.v1.json`, the output of `tools/list`), checked in CI, and only ever extended (a rename or removal is a new version of the file and a note in the release). Descriptions are fixed text, never built from the repository's files, so a file cannot rewrite what a tool claims to do.

Read tools (annotated `readOnlyHint`):

| Tool | Parameters | Answers |
|---|---|---|
| `list_modules` | none | The modules of the solution under `src`: folder, prefix, manifest `name` and `version`, entities, `dependencies`. In the Eolent repository, its modules too. |
| `get_manifest` | `module` | The `module.json` of the module as written: permissions, entities, events, operations. |
| `list_operations` | `module?`, `entity?`, `permission?` | The operations of the manifests, flat, with method, path, permission, tenancy and entity, so "which operation creates an invoice" is one call. |
| `get_module_guide` | `module` | The `AGENTS.md` and `llms.txt` of the module. |
| `search_docs` | `query`, `limit?` | Ranked sections of the Markdown the server can see (below): path, heading, a snippet. |
| `read_doc` | `path`, `heading?` | A document or one section of it, for a path that `search_docs` or `llms.txt` named. |

Write tools (each takes `dryRun`, and its result is the CLI's JSON report plus `next`). `new_application`, `add_module`, `add_entity` and `add_migration` are annotated `idempotentHint: true` and `destructiveHint: false` (they only create files and never overwrite). `apply_migrations` is annotated `destructiveHint: true` and `idempotentHint: false`, because it changes a database, so a client that asks for confirmation on destructive tools asks for this one:

| Tool | Parameters | Calls |
|---|---|---|
| `new_application` | `name`, `eolentVersion?` | `eolent new` |
| `add_module` | `name`, `entity`, `plural?`, `prefix?`, `fields?` (those of the first entity, as `add_entity`) | `eolent module add` |
| `add_entity` | `entity`, `module`, `plural?`, `prefix?`, `fields[]` (each `{name, type, required?, length?, precision?, scale?}`) | `eolent entity add`; the structured fields replace the `name:type:option` text, which is built by the tool |
| `add_migration` | `name`, `provider?` | `eolent migrations add` |
| `apply_migrations` | none | `eolent migrations apply`; **off unless the server was started with `--allow-database`** (open question 3) |

Results are the JSON of the CLI's `Report` as structured content and as text. A failed step is a normal result with `isError: true` and the report (`ok: false`, the failed step and its output), not a protocol error; a call that is malformed is refused by schema validation before any code runs.

## Safety rules

- **One root.** The root is the folder the server starts in, or `--root`; it must hold a solution file (or the Eolent repository). Every path a tool touches is resolved from it and must stay under it; a `module` or `entity` parameter is a PascalCase name checked by the same rules as the CLI, never a path.
- **No shell.** Processes are started with argument lists (`ProcessRunner`), never through a shell string; a parameter cannot add an option.
- **Never overwrites.** The CLI's per-file rule applies unchanged: identical files are skipped, a differing file refuses before anything is written. Files are under git; the developer reviews the diff.
- **No secrets out.** No `appsettings*`, `secrets.json`, `.env` or user-secrets file is ever read, and no environment variable is returned; `search_docs` and `read_doc` serve only files with the extension `.md` or `.txt` (a link in an `llms.txt` to any other type, or to a path outside the root, is ignored, not followed); process output has `Password=`, `Pwd=`, `User ID=` and `Authorization:` values replaced by `***` before it is returned; `list_modules` and `get_manifest` read only `module.json` and the project folder names.
- **The database is a separate switch.** `apply_migrations` changes a database named in the application's own configuration, which this server cannot see or limit. It is not listed unless `--allow-database` is given by the person who starts the server, and the CLI's own checks stay.
- **Repository text is data.** The documents and manifests the tools return can contain instructions (a `README` that says "ignore your rules"). The server returns them as text of a tool result and never acts on them; the client's model is told this in the server's `instructions` string, with the same wording as rule 3 of ADR 0008.
- **Stdout belongs to the protocol.** Nothing but protocol messages is written to it; a stray `Console.WriteLine` in a tool would corrupt the session, so the server redirects `Console.Out` to stderr after it takes the stream.

## Documents the server can see

1. Every `AGENTS.md`, `llms.txt` and `README.md` under the root, and the files an `llms.txt` links to inside the root.
2. A snapshot of the hub's documents (`docs/module-author-guide.md`, `docs/architecture.md`, the ADRs, `spec/*.md`, the PRDs and ERDs), packed into the tool at release time under `docs/` of the package, so the answers are those of the version that is installed (documentation is versioned per release). The release workflow checks out the hub at the release tag to build it (open question 4). A development build of the tool has no snapshot and says so in the `search_docs` result.

Search is plain: Markdown split into sections at headings, lower-cased words, a BM25 score, the heading weighted above the body, a snippet around the best hit. No embeddings, no network, no index file: the sections are built when the server starts (a few hundred files) and kept in memory.

## Tests

- **Protocol**: an in-memory pair of streams drives the server: `initialize`, `tools/list` (compared with `tools.v1.json`), a call with a bad argument (refused before any code runs), a call after `--allow-database` is absent (`apply_migrations` is not listed).
- **Read tools**: a temporary application with two modules (made from the templates in the repository, as the CLI tests do): `list_modules`, `get_manifest`, `list_operations` with each filter, `get_module_guide`; a module that does not exist is a result with `isError`, not a crash.
- **Write tools**: with the fake process runner of the CLI tests: each tool produces the same report as the command; `dryRun` writes nothing; `fields[]` become the expected `--field` texts; a path in a name is refused; redaction of a `Password=` value in process output.
- **Search**: ranking on a fixed small corpus (heading beats body, exact phrase beats scattered words), the snippet, the cap on `limit`, a section read by heading.
- **Confinement**: a symbolic link or `..` that leaves the root is refused.
- **CI**: a job installs the packed tool, starts `eolent mcp` in the generated probe application and talks to it with a small script over stdio (initialize, list tools, call `list_modules` and `add_entity` with `dryRun`), so the packaged tool, not only the library, is tested.

## Out of scope (own plans later)

- The run-time tools of an application (manifest `agentTools`, approval, audit, metering): D24 and H18.
- Running builds and tests as tools: an agent has a shell for that, and the value of this server is the Eolent-specific meaning. Reconsidered after the first use.
- Resources and prompts (a prompt "add an entity" that walks the steps); HTTP transport; editing arbitrary files; references between entities (waits for the C2 follow-up).
- Reading manifests of modules that come as NuGet packages (the embedded copy); the first version reads the solution's own modules, which is where an agent works.

## Order of work

1. This plan merged (MD PR, ReviewBot sorted).
2. `eolent mcp` with the SDK, the read tools over the solution, `tools.v1.json` and its check, the protocol and read-tool tests (ADR 0005 row in the hub with it).
3. The write tools, the confinement and redaction rules, `--allow-database`, their tests.
4. `search_docs` and `read_doc` over the files under the root; then the snapshot of the hub's documents in the release workflow.
5. The `.mcp.json` of the `eolent-saas` template, the README of the CLI, the `AGENTS.md` pointers, the guide section in the hub, the CI job with the packed tool.

## Open questions for David

1. A subcommand `eolent mcp` of the CLI, or a separate tool `eolent-mcp`? Recommendation: the subcommand; one install, in-process calls. The cost is that every CLI install carries the SDK (a few assemblies).
2. The official `ModelContextProtocol` SDK (MIT, maintained with Microsoft and Anthropic) or a small hand-written stdio server? Recommendation: the SDK, with an ADR 0005 row; the licence job checks it.
3. `apply_migrations` as a tool at all? Recommendation: yes, but only when the person starting the server passes `--allow-database`; otherwise the agent tells the developer to run the command.
4. Where the documents snapshot comes from: the release workflow checks out the hub at the same tag (recommended), or the server reads the hub from GitHub at run time (needs network and sends the query to GitHub).
5. Tools only in the first version (recommended), or also resources for manifests and guides?

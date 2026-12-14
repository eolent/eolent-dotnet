@AGENTS.md

## Claude Code

This file only imports the guide that every coding agent reads. Keep the rules in `AGENTS.md`, so that Claude Code and other agents follow the same ones, and add Claude-specific notes below this line only when they differ. Claude Code reads `CLAUDE.md`, not `AGENTS.md`, so keep the import rather than a copy of the guide, which would drift. GitHub Copilot CLI reads both files and does not see that the import repeats `AGENTS.md`, so it loads the guide twice, at the cost of the guide's tokens on each request (mostly served from its prompt cache).

- `.mcp.json` registers the development-time MCP server (`eolent mcp`, started with `dnx` at this application's Eolent version, see `AGENTS.md`). Claude Code asks you to approve a project-scoped server the first time you start it in this folder; approve it, or run `eolent` commands yourself. Claude Code reads `.mcp.json` when it starts in this folder: if the application was created during a session, continue that session here (`claude -c`) to load the server.
- Run `dotnet build`, `dotnet test` and `ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host -- --manifests=check` after a change: they fail fast on the layer rules, and the manifest check needs no database (`AGENTS.md`, "Checks", explains why it runs in Development).

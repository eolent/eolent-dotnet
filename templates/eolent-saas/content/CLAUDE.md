@AGENTS.md

## Claude Code

This file only imports the guide that every coding agent reads. Keep the rules in `AGENTS.md`, so that Claude Code and other agents follow the same ones, and add Claude-specific notes below this line only when they differ.

- `.mcp.json` registers the development-time MCP server (`eolent mcp`). Claude Code asks you to approve a project-scoped server the first time you start it in this folder; approve it, or run `eolent` commands yourself.
- Run `dotnet build`, `dotnet test` and `ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host -- --manifests=check` after a change: they fail fast on the layer rules, and the manifest check needs no database (`AGENTS.md`, "Checks", explains why it runs in Development).

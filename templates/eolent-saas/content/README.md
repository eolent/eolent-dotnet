# AppPrefix

An application on [Eolent](https://github.com/eolent/eolent).

```bash
dotnet restore
dotnet test
dotnet run --project src/AppPrefix.Host     # needs PostgreSQL: set APP_CONNECTION, or use the default in Program.cs
```

To sign in you need an identity provider and a first tenant: see "Run it locally" in [AGENTS.md](AGENTS.md).

See [AGENTS.md](AGENTS.md) for the layout, how to add a module and the rules.

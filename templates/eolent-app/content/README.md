# AppPrefix

An application on [Eolent](https://github.com/eolent/eolent).

```bash
dotnet restore
dotnet test
dotnet run --project src/AppPrefix.Host     # needs PostgreSQL: set APP_CONNECTION, or use the default in Program.cs
```

The import tests need Docker: without it `dotnet test` skips them and says why; in CI (the variable `CI` is set) they fail instead.

<!--#if (AuthOwn)-->
To sign in the host issues its own tokens (`Tokens:SigningKey`; the accounts and the login are yours): "How people sign in: the host's own tokens" in [AGENTS.md](AGENTS.md) says what is in place, how to mint a development token and what to write.
<!--#elseif (Single)-->
To sign in you need an identity provider (no tenant claim: this application has one built-in tenant) and a first administrator: "Run it locally" in [AGENTS.md](AGENTS.md) starts a local reference provider (`deploy/reference-idp` of eolent-dotnet) and lists the known gotchas.
<!--#else-->
To sign in you need an identity provider and a first tenant: "Run it locally" in [AGENTS.md](AGENTS.md) starts a local reference provider (`deploy/reference-idp` of eolent-dotnet) and lists the known gotchas.
<!--#endif-->

See [AGENTS.md](AGENTS.md) for the layout, how to add a module and the rules.

To run it for real on a machine of your own (HTTPS, PostgreSQL, backups and a tested restore), follow [DEPLOYMENT.md](DEPLOYMENT.md).

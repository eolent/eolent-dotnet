# Eolent.Cli

The `eolent` command line for applications built on Eolent.

```bash
dotnet tool install --global Eolent.Cli
dotnet new install Eolent.Templates
eolent new Acme
cd Acme
eolent module add Billing --entity Invoice --plural Invoices
eolent migrations add Initial
```

Every command takes `--json` (one JSON report on stdout, for agents) and `--dry-run` (changes nothing, lists the steps). Commands are idempotent: a step that is already done is reported as `skipped`.
Exit codes: 0 done, 1 a step failed, 2 the command line is wrong.

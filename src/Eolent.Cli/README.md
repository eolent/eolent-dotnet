# Eolent.Cli

The `eolent` command line for applications built on Eolent.

```bash
dotnet tool install --global Eolent.Cli
dotnet new install Eolent.Templates
eolent new Acme
cd Acme
eolent module add Billing --entity Invoice --plural Invoices
eolent entity add Customer --module Billing --field name:string:required --field limit:decimal:precision=18,2
eolent migrations add Initial
```

`entity add` writes the files of one more entity in every layer of the module (entity, rules and validators, store, service, lookup for other modules, endpoints, tests), registers it, maps its endpoints, adds its permissions and manifest entry, and runs the module's tests so that `module.json` gets the operations from the endpoints. Fields: `--field name:type[:option]...` with the types `string`, `int`, `long`, `decimal`, `bool`, `date`, `datetime`, `guid` and the options `required`, a length (`string:200`, default 100) and `precision=P,S` (`decimal`, default 18,4); the first text field names a row in lookups; without `--field` the entity has `name:string:required`. It never overwrites a file: the same command again is a no-op, a half-done run is completed, and a file that differs is refused. It does not create a migration.

Every command takes `--json` (one JSON report on stdout, for agents) and `--dry-run` (changes nothing, lists the steps). Commands are idempotent: a step that is already done is reported as `skipped`.
Exit codes: 0 done, 1 a step failed, 2 the command line is wrong.

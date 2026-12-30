# Loading the data of an old application

A load moves the records of an application that is being replaced into an Eolent application (hub `spec/load.md`, ADR 0045). The records go in through the application's own creates, so every rule of a module holds; a second run updates what changed; a check compares the old data with the new; a close ends it.

The load is a program of its own, `src/<App>.Load`, that registers what the host registers and one writer per entity. The web host never references `Eolent.Kernel.Load`.

## Start

1. Describe the old database: `eolent db import --module <Name> [--describe names.json]` writes `import/<Name>.import.json` from a PostgreSQL or SQL Server database, read-only. Edit it where it asks.
2. `eolent load add [--source <name>]` makes the load project and `load/mapping.json`, and makes the load key in `load/load-key.env`. Without a report it reads `--describe <names.json>` alone, which names tables and columns and no more.
3. Read `load/gaps.md`: every table, column and required field the command could not fill in. Finish the mapping by hand; add the writers that are missing to `Program.cs`.
4. `eolent migrations add AddLoadMap` and apply it: the application owns the tables of the load.

`load add` keeps every file that exists. The generated mapping assumes the time zone UTC, maps columns to fields of the same name, turns a foreign key into a `ref`, and writes a count per entity and a sum per decimal field, by month where the record has a date. It is a first draft: the checks are what the person accepts the load by, so read them.

It does not fill in users (`"users"` needs an `ILoadUserDirectory` of the application), number series, merge rules, joins of a record that lies over several tables, or transforms.

## Variables

| Variable | What |
|---|---|
| `APP_CONNECTION` | The database of the application that is loaded. |
| `EOLENT_LOAD_SOURCE` | The old PostgreSQL database. Give the load a user that only reads. `--folder <folder>` reads `<table>.json` files instead. |
| `EOLENT_LOAD_KEY` | The load key, for a run: `set -a; . load/load-key.env; set +a`. The ids of the loaded records come from it: keep a copy outside the repository, never commit it. |
| `EOLENT_LOAD_TENANT` | The tenant, or `--tenant <id>`; a single-tenant application needs neither. |

## Commands

| Command | What it does |
|---|---|
| `eolent load plan` | Reads and transforms everything, writes nothing, and says what would be rejected, marked, merged and left out, which entities have no `"import"` in their manifest, and whether the source user can write. |
| `eolent load duplicates` | Writes `load/merge.csv`: groups of duplicates by the mapping's `merge` rules. A person confirms them in the file. |
| `eolent load run` | Loads. `--overwrite <Module.Entity>` and `--delete-gone` change or delete what a second run would otherwise keep; without a terminal they also need `--confirm-changes`. |
| `eolent load check` | Compares old and new, and writes `load/report/report.html` and `report.json`. A difference fails until it is accepted in `load/accepted.json` with its amount and a reason. |
| `eolent load close` | Ends the load after a passed check; asks for a yes, or `--confirm`. A later run needs `--reopen`. |

Each takes `--json`; `--dry-run` writes nothing (`run --dry-run` is a plan; a dry check does not count for a close). The `eolent` command passes no terminal on, so it cannot ask: run the project itself (`dotnet run --project src/<App>.Load -- close`) to be asked.

An agent passes `--confirm` or `--confirm-changes` only with the consent of the person whose data it is.

## Personal data

`load/users.csv`, `load/merge.csv` and `load/report/` hold personal data: they are readable by their owner only and `load add` puts them in `.gitignore`. The load writes no value of an old record to a log.

## Large databases

Measured on PostgreSQL with 1,000,000 records (`build/measure-load.sh`, a laptop, process memory including the runtime):

| Command | Time | Memory |
|---|---|---|
| `check` | about 35 s | about 250 MB, whatever the size |
| `duplicates` | about 4 s | about 620 MB at its peak; it grows by about 400 MB per million old rows |
| `plan` | not measured | not measured; it keeps the identifiers of the rows in memory, so it grows with them |
| `run` | not measured | not measured |

## Nobody writes during a check

`check` reads the new data in many statements, not in one state of the database. Keep the application closed to writes from the start of the check to the close: a report holds only if nobody wrote meanwhile, and says so. A record written during a check can be missed or counted in one check and not in another.

## What only a run shows

`plan` does not write, so unique values, references the database enforces and the rules of the modules show only in a run. Rehearse into a database that is thrown away.

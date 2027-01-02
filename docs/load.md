# Loading the data of an old application

A load moves the records of an application that is being replaced into an Eolent application (hub `spec/load.md`, ADR 0045). The records go in through the modules of the application: through their loading operations, else their creates, so the rules of a module hold; a second run updates what changed; a check compares the old data with the new; a close ends it.

The load is a program of its own, `src/<App>.Load`, that registers what the host registers and one writer per entity. The web host never references `Eolent.Kernel.Load`.

## Start

1. Describe the old database: `eolent db import --module <Name> --for-load [--describe names.json]` writes `import/<Name>.import.json` from a PostgreSQL or SQL Server database, read-only. Edit it where it asks. `--for-load` leaves out the adoption and rollback scripts and the questions that only an adoption of the database needs.
2. `eolent load add [--source <name>]` makes the load project and `load/mapping.json`, and makes the load key in `load/load-key.env`. Without a report it reads `--describe <names.json>` alone, which names tables and columns and no more. With a report, a names file says which entity and field a table or column is, before what the report reads. A table is named as it is, or `<Module>.<table>` where the reports of two modules have a table of one name. A name that is no table or column of the reports is listed in what `load add` answers. When no table has the name of an entity of the application, `load add` writes nothing but a proposal, `load/names.json`: the names as the tool reads them and `"?"` where you decide. Fill it in and run `load add --describe load/names.json`; what stays `"?"` is not loaded.
3. Read `load/gaps.md`: every table, column and required field the command could not fill in. Finish the mapping by hand; add the writers that are missing to `Program.cs`.
4. `eolent migrations add AddLoadMap` and apply it: the application owns the tables of the load.

**Add-ons.** For each installed add-on that brings writers for a load (Parties, Invoicing, Payments: the host registers its module), `load add` adds its package `Eolent.<Name>.Load` and calls `Add<Name>LoadWriters()`, which register its writers and number series. It does not map their tables: `gaps.md` names each table that belongs to an add-on, and you add its entry to the mapping. What the host must say for such a load to run is in `gaps.md` before the first run (the load of Payments needs `new InvoicingModule { AcceptsPaymentState = true }`).

**A repeat** adds to the load project what the application got since: a module's registration, a new `builder.Services.Add...` statement of the host, the writers of an add-on and of an entity. What is already in `Program.cs` stays as you wrote it, and `mapping.json` is never changed. What it cannot place, and an entity that the mapping has no entry for, are printed once and added to `gaps.md`; an item that you delete there is not listed again, and one for something to place by hand goes once it is there. `load/added.txt` names what the command has put into the load project: what you removed is not added again, and deleting its line there has it added.

`load add` keeps every other file that exists. The generated mapping assumes the time zone UTC, maps columns to fields of the same name, turns a foreign key into a `ref`, and writes a count per entity and a sum per decimal field, by month where the record has a date. A column of numbers or text that goes into a field with fixed values gets a `map`, with the codes the report read, and `gaps.md` says what is left to fill in: each `"?"`. It is a first draft: the checks are what the person accepts the load by, so read them.

It does not fill in users (`"users"` needs an `ILoadUserDirectory` of the application), number series, merge rules, joins of a record that lies over several tables, or transforms.

## The loading operation of a module

`eolent entity add` and `module add` write for every entity, except a mirror, a column `legacyId`, a request `Load<Entity>`, the methods `LoadAsync` and `ReloadAsync` of its service and a class `<Entity>BusinessRules`. `load add` then writes a writer that calls them.

A load goes the same way as a create: one private method of the service does both, so what you add to it holds for a load too. A rule that the old data may break belongs into `<Entity>BusinessRules.Check`, with a code of its own. A create and a change refuse a record that breaks it, whether or not its code is in `LoadMayMark`, which only changes what a load does: a marked record cannot be changed in the application unless the change puts it right, and a new rule also refuses changes of records that were there before it. A load refuses a broken rule too, until you add the code to `LoadMayMark`: then the record is written as it is and marked, and the report lists it. What a load does differently:

- It writes the fields that only the module writes (`--server`), the old `createdAt` and `updatedAt`, and `legacyId`.
- A department is taken as the old record has it, when it is an active one; there is no caller whose departments could be asked. A record without an owner or department is marked `no-owner`; when a changed old record no longer has a department, the record loses it too.
- It can only be called by a load: elsewhere the method throws.

An entity that was generated before has no loading operation. It is loaded by its create, which refuses every row that breaks a rule, and a changed old row is listed as `not-updatable`. To give it one, run `entity add` with the same definition in a scratch folder and copy the parts over; `legacyId` needs a migration.

A writer can also leave a row out, for an old row for which there is nothing to write: its create calls `LoadRecord.LeaveOut(code)` with a code that the writer names in `LoadWriter.MayLeaveOut`. Nothing is written, the row counts as left out, the report lists it with the code, and the next run asks again.

A `--server` field that the mapping leaves out stays as a create would write it.

`legacyId` is compared exactly on both databases: keys that differ only in case are two records. A generated `LegacyId` says so with `HasExactText()`, which gives the column a binary collation on SQL Server. One thing remains on SQL Server: two keys that differ only in spaces at their end count as one, and the second row is rejected as a duplicate.

## Lines of a record

The lines of a record (`entity add --lines-of`) are loaded by an entry of their own, one old row one line. `entity add --lines-of` writes their loading operation (`<Line>Service` with `Load<Line>`, for a load program only: no API has it), and `load add` writes the entry.

- The mapping names the record in the id property of the line (`orderId`), with `ref` to the record's entity.
- A line goes to the place of its `position` where the mapping fills one, else after the last line of its record, in the order of `key`.
- The amounts and the record's total are computed from the stored lines by the function a save uses. Where the old data keeps a total of its own, compare it with a sum check on the record's total.
- More lines than the limit are rejected (`Eolent.Validation.OutOfRange`), and so is a line that the old data moved to another record (`Eolent.Validation.Invalid`).
- A line has no version: the load keeps a fingerprint of its stored values. A second run updates a line nobody changed, keeps a person's change and lists a deleted one. `--delete-gone` does not delete lines.

Lines that an earlier release wrote have no loading operation: run the same `eolent entity add <Line> --module <Module> --lines-of <Record>` again, with the `--field` and `--total` of the first time. It adds what is missing and keeps the rest.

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
| `eolent load run` | Loads. `--overwrite <Module.Entity>` and `--delete-gone` change or delete what a second run would otherwise keep; without a terminal they also need `--confirm-changes`. A record is gone when no old row that the mapping reads and keeps has its key: a row that `where` now leaves out counts too, so check the list of `gone` records of a run before you add `--delete-gone`, above all after you narrowed a `where`. The confirmation and the report count the two cases apart: an old row that is no longer there, and one that is there but left out. |
| `eolent load check` | Compares old and new, and writes `load/report/report.html` and `report.json`. A difference fails until it is accepted in `load/accepted.json` with its amount and a reason; a rejected row with its `entity`, `legacyId` and the `code` of the rejection; a conflict with `entity` and `legacyId`. A check's `expected` total is information: the report shows it and nothing judges it. |
| `eolent load close` | Ends the load after a passed check; asks for a yes, or `--confirm`. A later run needs `--reopen`. |

**An entity that no check names**, such as one of an add-on whose entry you wrote by hand, is compared by what can be compared without one: that every old row has its record (`rows:<Module.Entity>`), the sum of each decimal or money field that every entry fills from a plain `column` (`sum:<Module.Entity>.<field>`), and each old row against its record, value by value (`values:<Module.Entity>.<field>`: how many records had a value in the old row, and how many of them hold it). A record that differs is listed with `value-differs` and the field, the first 1000 of each entity; the sums count them all. Money is compared with its currency, a reference by the record it points to, and what a module keeps in other tables, such as the lines of a document, by the number of items and the sums of their amounts (`rows:<Module.Entity>.<field>`, `sum:<Module.Entity>.<field>.<member>`), where the module says how to read them. A difference is accepted like any other. The report lists the entity in `notCompared`, with the fields that were compared and, in `uncompared`, those that were not: a field that the record does not hold under the same name and the module does not say how to read, and a user. Also not compared: a field that the old row leaves empty, and the values of a row that was merged into another or that is a conflict. Add a check for what matters. A check in code says which entities it compares: `AddEolentLoadCheck(id, check, ["Invoicing.Invoice"])`.

A module's writer says how to read what the record does not hold in a property of the same name (`LoadWriter.Stored`), what it must read from another record (`LoadWriter.Reads`: for many records at once; a record with no entry is not compared, and the report counts such rows per field), what is kept in other tables (`LoadWriter.Parts`), and how it stores a text that it does not keep as given, such as a number without its punctuation (`LoadWriter.AsStored`).

Each takes `--json`; `--dry-run` writes nothing, with one exception: a `check --dry-run` that fails takes the pass of an earlier check away. (`run --dry-run` is a plan; a dry check does not count for a close.) The `eolent` command passes no terminal on, so it cannot ask: run the project itself (`dotnet run --project src/<App>.Load -- close`) to be asked.

A run that stops goes on when it is started again. When the connection is lost while a batch is committed, the load does not write that batch again, because it may have arrived: the run stops, and the next one finds what did. This holds for the batches of records, history and files. The rows of merged duplicates and `close` are saved on their own and are not covered: a repeated close writes the same values again, and a repeated save of merged rows can only be refused by their keys, which stops the run. A file whose commit did not arrive is added again by the next run; the content that the lost commit left has no row, and the cleanup of the files removes it after 7 days.

An agent passes `--confirm` or `--confirm-changes` only with the consent of the person whose data it is.

## Old change history

`history` in the mapping names a table of old changes, one change in a row. Each becomes an entry of the audit log of the loaded record, with the time it happened and `x-component` `load`, so it cannot pass for something the application did itself. It needs the audit module, and an entity with auditing.

```json
"history": [
  { "entity": "Sales.Invoice", "table": "invoices", "from": "invoice_changes", "key": ["id"], "record": ["invoice_id"],
    "at": "changed_at", "user": "changed_by", "kind": { "column": "action", "map": { "I": "create", "U": "update" } },
    "changes": [{ "field": "status", "old": "old_value", "new": "new_value", "when": [{ "column": "field_name", "equals": "state" }] }] }
]
```

`table` is the name of the entry that loads the records. The log is read by more people than the records are, so it holds little:

- A secret, a property in `sensitiveProperties`, a reference or any id is recorded as changed, without values.
- A text has its values only when its change says `"confirmed": true`: confirm a field only when it cannot name a person.
- A value that cannot be read as the field's type makes that change one without values: the entry records only that the field changed.
- `user` gives `x-sourceUserId` only when the column holds a whole number or a UUID. A column of names or addresses gives none.

`eolent load plan` says for each table which fields would be in the log with values. Read it before the run: **an entry cannot be taken back**, and an old row that is changed later is not carried again. So try a load on a database that you throw away.

If the deployment removes audit entries after some time, say so with `--history-retention-days <n>`: older changes are not written, and the report lists them. History of an erased or deleted record is not carried.

## Old files

`files` in the mapping names a table of old files, one file in a row, and the folder that holds them. Each is added to the loaded record through the files module, with its rules for names, types, sizes and scanning.

```json
"files": [
  { "entity": "Sales.Invoice", "table": "invoices", "from": "invoice_scans", "record": ["invoice_id"],
    "path": "file_path", "name": "title", "folder": "old-files" }
]
```

The load program needs the files module, its settings and `AddRecordFiles<T>` for the entity, as the host has them. A `folder` that is not absolute starts at the folder of the mapping file. A path cannot leave the folder, also not through a link.

- A missing or refused file is listed (`missing-file`, `refused-file`) with the old key of its record, and the run goes on. An error while storing a file (the file store or the database) stops the run; a second run adds what is left. `eolent load plan` counts the missing ones and the ones outside the folder; it does not check type, size or scan.
- A repeat adds nothing twice: the same path with the same content on the same record is remembered, also after a person removed the file. A changed file is added as a further file.
- A file goes when the row of its record is deleted: by a delete (`--delete-gone` too), or by an erasure that deletes the record. The load map's rows of its files go with them. `ILoadErasure.ForgetAsync` forgets what the load holds and removes no file: an erasure that keeps the record must remove its files itself (`IRecordFiles.RemoveAllAsync`). An old row that is gone leaves the file.

## Erased records

A row that refers to a record that was erased here is rejected with `Eolent.Load.ReferenceErased` and the name of the field, also when the record had been merged into the erased one. It tells an erasure apart from a reference that the mapping gets wrong (`Eolent.Validation.UnknownValue`).

## Personal data

`load/users.csv`, `load/merge.csv` and `load/report/` hold personal data: they are readable by their owner only and `load add` puts them in `.gitignore`. The load writes no value of an old record to a log.

The database also keeps legacy identifiers: in the load map, until the record is erased, and in `eolent_load_line`, with what the last run said about old rows. A rejected row has no record, so no erasure removes its line: it stays until the next run of the source, also after the load is closed, because `check` reads it.

An erasure of a loaded record takes a passed check away: the check saw a record that is gone. Run `check` again before `close`; the old row is still there, so accept the difference.

## Large databases

Measured on PostgreSQL with `build/measure-load.sh`: a test application with customers and ten times as many invoices, four fifths of them with a paid date. The machine was a laptop with 10 processor cores, busy with other work, and PostgreSQL in a container with 8 GB. Memory is the peak of the whole process, the runtime included.

| Command | 11,000 rows: time, memory | 220,000 rows: time, memory |
|---|---|---|
| `plan` | 0.9 s, 197 MB | 4.5 s, 226 MB |
| `run`, the first | 58 s, 252 MB | 8 min 40 s, 275 MB |
| `run` again, nothing changed | 0.4 s, 249 MB | 12 s, 295 MB |
| `check` | 0.4 s, 250 MB | 4.8 s, 259 MB |
| `duplicates` | under 0.1 s, 233 MB | 0.2 s, 239 MB |
| the counting pass of `run` with overwrite | 0.2 s, 249 MB | 3.6 s, 271 MB |

- The first run takes its time in the database, not in the tool: every record is created by the application's own create, one row at a time. It loaded about 400 rows a second here, so a million rows would take about 40 minutes (not measured).
- A run reads a table of the old database up to three times (for the number series, for what a confirmation asks about, and to load), and asks once for each user and each series. None of this showed in the times above.
- Memory grows little with the rows: the tool keeps a short key of each row, not the row and not the load map.
- Old files are not part of these figures: the test application has none.
- What does grow: `duplicates` keeps the rows of the entities that have a merge rule, about 400 MB for a million of them, `plan` keeps, for each unique rule, the values with the rows that hold them, and the report and `check` keep the rows that were marked or rejected.

## Nobody writes during a check

`check` reads the new data in many statements, not in one state of the database. Keep the application closed to writes from the start of the check to the close: a report holds only if nobody wrote meanwhile, and says so. A record written during a check can be missed or counted in one check and not in another.

## When a command stops

A command that stops says the type of the error, the code of the database and what to do about it. It never prints the message of the database, which can repeat a value of a record; `--verbose` adds where in the code the error was thrown. What the batches before committed stays, and the same command goes on.

## Unique values

`plan` names the rows that a unique rule will refuse: two old rows with one value of a property that only one record may hold, and a value that a record of the application holds already. It lists the entity, the fields, the rule and the old rows, never the value, and it counts the rows that would be rejected only because the row they refer to is. For each unique rule it reads the records of the entity that the application already holds once more, page by page. There is no option that loads them anyway: merge the rows (a rule in `merge`, then `duplicates`, then confirm the groups), or map the field so that the values differ.

The rules it knows are the unique indexes of the application's model over fields that a mapping sets, and the rules that a writer declares for what a module checks in its code:

```csharp
new LoadWriter<CreateCompany>
{
    // ...
    Unique = [new LoadUniqueRule(["taxNumber"], "Parties.Company.TaxNumberExists") { Compare = static number => number.Replace(" ", string.Empty).ToUpperInvariant() }],
}
```

An index with a filter is read only when the filter is made of "is not null" and "not deleted" conditions joined by AND; one that leaves deleted records out is compared with the records that are not deleted. Texts are compared as the database compares them: without case on SQL Server, unless the column compares exactly; spaces at the end count, except on SQL Server and in a column of a fixed width.

## What only a run shows

`plan` does not write, so the rules of the modules, references the database enforces and unique values that neither the model nor a writer declares show only in a run. Rehearse into a database that is thrown away.

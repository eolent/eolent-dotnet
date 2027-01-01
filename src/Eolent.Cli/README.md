# Eolent.Cli

The `eolent` command line for applications built on Eolent.

```bash
dotnet tool install --global Eolent.Cli
dotnet new install Eolent.Templates
eolent new Acme
cd Acme
eolent module add Billing --entity Invoice --plural Invoices --field number:string:required --field total:decimal
eolent entity add Customer --module Billing --field name:string:required --field limit:decimal:precision=18,2
eolent migrations add Initial
```

`eolent new Acme` makes the application in a folder `Acme/`; `eolent new Acme --here` makes it in the current folder, which may hold hidden files such as `.git` and the files of a repository (`README*`, `LICENSE*`, `LICENCE*`, `COPYING*`, `NOTICE*`, `CODE_OF_CONDUCT.md`, `CONTRIBUTING.md`, `SECURITY.md`) and nothing else; none of them is changed, and an existing `README.md` is kept and the application's own is left out (the step `keep` in the report). Any other file that the template also writes, such as `.gitignore`, stops the command: the template never overwrites a file; the name still names the projects; the MCP tool `new_application` has the field `here`).

The path of an entity is its plural in lower case with a hyphen between the words (`WorkItems` is `/api/v1/work-items`, a record `/api/v1/work-items/{workItemId}`). A command on an entity that exists takes the path from the entity's endpoints, so an entity made by an earlier release keeps `/api/v1/workitems`.

`entity add` writes the files of one more entity in every layer of the module (entity, rules and validators, store, service, lookup for other modules, endpoints, tests), registers it, maps its endpoints, adds its permissions and manifest entry, and runs the module's tests so that `module.json` gets the operations from the endpoints. Fields: `--field name:type[:option]...` with the types `string` (up to 4,000 characters), `text` (long text: 20,000 characters, or a length up to 40,000, such as `notes:text:30000`; a textarea on the form, not a column of the list, not sortable, never the name of a row, not a key; the items of a list do not have it, reading one record does, and the export of a list leaves it out; with `--ui` the application is on `0.2.0-alpha.21` or later), `int`, `long`, `decimal`, `bool`, `date`, `datetime`, `guid` and the options `required`, a length (`string:200`, default 100), `group=Title` (the fields of one title are a section of the form and of the record page, after the fields without a group; written to the definition as `groups`; with `--ui` the application is on `0.2.0-alpha.21` or later; `group` of `add_entity`), `precision=P,S` (`decimal`, default 18,4) and `ref=Entity` (a `guid` that holds the id of another entity of the module: the list of the entity filters by it, `filter[<field>]=<id>,...`, a create or change that names a row the tenant does not have is `400` at the field's pointer, `required` makes it required, and there is no foreign key; with `--ui` its form gets a picker of that entity, which must have its definition and a list that searches), `values=A|B|C` (a `string` that takes one of a fixed list of codes the code relies on, such as `status:string:values=Open|InProgress|Closed:default=Open`; quote it in a shell) and `default=A` (the value a new row takes, one of its values); a row is named in lookups, pickers and searches by the first required text field a client writes, else by the first optional one (a field of fixed values only when there is no other; a `server` field and a secret never); an entity needs no text field: without one the row is named by its `--key` (written culture-invariant), and without a key by a short id, the last eight hexadecimal digits of its id (the lookup answers the short id alone, a screen puts the entity's label before it; the search takes four characters or more of it and an empty search lists the newest; the search of a key or a short id scans the tenant's rows, no column or index is added); `--lookup` (with `--row Code[=Name]`, repeated) makes a list a tenant manages, such as priorities: the fields `name`, `code` (unique in the tenant: a code another row has is `400` at `/code`) and `sortOrder`, a list that sorts by `sortOrder` (`sort=sortOrder`), and starting rows that the module adds to every tenant through the kernel's `ITenantSeed` (at the host's start and for a new tenant), while the tenant has none (so a tenant that deletes every row gets the starting rows back at the next start: keep one row, or change the seed); its definition and every reference to it say `lookup: true`; without `--field` the entity has `name:string:required`. Every entity gets its definition for the web project, `src/<Prefix>.<Module>/entities/<Entity>.json` (`definitionVersion` 2, which `@eolent/web` reads from `0.2.0-alpha.7`; an application of an older release gets version 1, without values); with `--ui` the screens are written from it by `@eolent/web` (run through npx; Node.js 22.18 or later). It never overwrites a file: the same command again is a no-op (it writes a definition that is missing, for an entity made before definitions existed), a half-done run is completed, and a file that differs is refused. It does not create a migration. A name whose code would not build is refused by `entity add` and `module add` with the reason: a type or a namespace the generated code uses (`Task`, `Guid`, `Route`, `Domain`, the module's name), a property of every entity (`Id`, `Version`), a keyword of a .NET language (`Case`, `Module`), or a name the analyzers reject (`String`, `WorkQueue`). The MCP tool `add_entity` takes the same fields, a reference as the field's `reference` (`ref=` on the command line), the codes as its `values` and `default`, and a lookup as `lookup` with its `rows`.

A new entity takes a path that no other module, and no other entity of its module, serves: `entity add` and `module add` read the manifests of your modules and of the installed packages (restoring the host first where needed) and refuse, before writing any file of yours, a plural whose path is taken, such as `Units` beside Invoicing. Give the entity another name or `--plural`. A dry run restores nothing: on a host that was never restored, or whose project file is newer than its restore, it does not see all paths of the installed packages, and says so. A manifest or a restore output that cannot be read or parsed stops the command with the reason, and so does an installed package of Eolent whose assembly is missing or unreadable.

Lists: `q` searches the field that names a row and composes with the filters, the sort and the cursor. The list is sorted by `createdAt`, by that field (when required) and by each `--sortable <field>` (a required number, date, instant or text of at most 500 characters), and filtered by `id`, the references, the fields with `values=` and each `--filterable <field>` (not a secret or a `text`); the field options `sortable` and `filterable` say the same. The search looks inside a value, which no ordinary index serves: it reads the tenant's rows.


`--number <Field>` numbers every new record from a gap-free series of the tenant: a read-only text such as `000001` that no request holds, unique per tenant, and the name of the record in lists and pickers. A create that fails takes no number. Change `AssignNumber` of the entity for a prefix or a year, before the first record. A load of old data cannot create such records (it keeps old numbers).

A natural key and server fields (for a mirror of an outside service): `--key <field>` gives the table a unique index on (tenant, key) and the store `FindByKeyAsync` and `RemoveAsync`; `--key-within <parent field>` makes the key unique within the parent (the index is on tenant, parent and key); with `--no-create --no-update` the entity is a mirror, and the generated block of the module's `AGENTS.md` says that a sync writes it through the store in one unit of work. The field option `server` (or `--server <field>`) marks a field only the module writes: it is in the answer and in no request, validator, generated sample body or web definition (a server field with `values` and `default` starts at its default). The use-case tests of every entity share one store in memory, `Memory<Entity>Store` in the test project (a partial class: add a query of the store there once). The MCP tool `add_entity` takes `key`, `keyWithin` and a field's `server`.

`action add <Module> <Entity> <verb> [--collection] [--request note:string:required,count:int] [--response entity|<Record>]` (MCP tool `add_action`) adds an action on one row (with `--collection`, on the whole collection: see below): `POST /api/v1/<plural>/{id}/actions/<verb>` (the verb in kebab case; `refresh-availability` and `RefreshAvailability` are the same), its request record and validator, its answer (the entity as it is after the action with its ETag, or a record of its own), the permission `<Module>.<Plural>.<Verb>` right after the entity's own in `module.json`, the use case `<Entity><Verb>Action` with the method to fill in, its registration and mapping, and a test with and without the permission; it then runs the module's tests so the manifest gets the operation. `--collection` (`collection: true`) makes it an action on the whole collection instead, `POST /api/v1/<plural>/actions/<verb>` (a sync of an outside catalogue, for example): it needs `--response <Record>` (there is no one row to answer with, so `--response entity` is refused), answers `200`, and its use case `<Entity><Verb>Action.RunAsync` takes the request only and returns the record. One verb is a row action or a collection action of an entity, never both.

`entity soft-delete <Module> <Entity>` also changes the screens that `--ui` wrote for the entity, in `web/` (or `--web <folder>`), with `eolent-web soft-delete` (`@eolent/web` `0.2.0-alpha.21` or later): the question before a removal, Undo, the Deleted view and the tests. Edits of your own are kept; a file edited where the change goes is listed for a hand change. An application converted by an earlier version runs the command again after raising `EolentVersion`. `--ui` with a soft delete needs `0.2.0-alpha.18` or later: an older web kit ignores it and writes the screens of a hard delete.

`attachments add <Module> <Entity>` (MCP tool `add_attachments`), or `--attachments` on `entity add`, gives the records of an entity files: list, add, download and remove under `/api/v1/<plural>/{id}/files`. Who may read the record lists and downloads, who may update it adds and removes, so the entity needs its update operation. It writes `<Entity>FilesEndpoints` and `<Entity>FilesTests` (a person without the permission, another tenant, the file under another record), registers the entity so that its files go when a record is deleted, adds the dependency on the files module to `module.json`, and the first time puts the files module into the host (`Eolent.Files` reference and version, `FilesModule`, the `THIRD-PARTY.md` row); the answer then names `eolent migrations add AddFiles`.

`history add <Module> <Entity>` (MCP tool `add_history`), or `--history` on `entity add`, gives the records of an entity a history: `GET /api/v1/<plural>/{id}/history` says who changed the record and when, newest first, with the old and new values and the names of linked records and people, read from the audit log. It takes `<Module>.<Plural>.ReadHistory` and `.Read`. The host needs the audit module. The history of a record with lines includes its lines.

`import add --entity <Entity> [--module <Module>]` (MCP tool `add_import`) gives an entity that exists an import; a new one gets it from `entity add` and `module add`: `POST /api/v1/<plural>/actions/import` with `{"dryRun": true, "rows": [...]}` checks rows and `"dryRun": false` creates them, all of them or none. The caller needs `<Module>.<Plural>.Import` and `.Create`. It needs the create operation; a required secret cannot be imported (no import takes a secret).

In an application with a web project, a list screen that `--ui` wrote while the entity had no import gets its _Import from Excel_ button from `import add`, and from `web sync`, with `eolent-web import` (`@eolent/web` `0.2.0-alpha.21` or later). Edits of your own are kept; a screen changed where the button goes is listed for a hand change. A screen that has the import's file is left alone, also when you took the button away.

A new entity has an import by default when it has a create and screens (`--ui`); the MCP argument `import` of `add_entity` and `add_module` is left out for that. `--no-import` (`import: false`) leaves it out, `--import` (`import: true`) asks for it also without `--ui`. Where the default cannot be met, the report has one line that says why the import was left out and the command goes on; `--import` refuses instead. An entity that exists is not given the default by a repeat.

- A row has the properties of the create request. A reference to another entity of the module may be given as a text (`partnerId` as `partner`), matched trimmed and without case against the linked entity's key, else the field that names it, or the code or name of a lookup. A key that is unique only within a parent can be ambiguous; an entity named by its short id (no key, no text field) cannot be looked up, so a row gives the id. The department of an `--owned department` entity may be given as `department`, its name, among the departments the caller may name (the caller's own, or all with the entity's `WriteAll`); any other name, also that of a department that exists, is `Eolent.Validation.UnknownValue` (`ImportReferences.Department` of the kernel, answered by the identity module through `IDepartmentNames`).
- A field that refers to the entity itself (`parentId:guid:ref=Category`, allowed with `--import`, not required, without `--ui`) may name an earlier row.
- A row whose key a record already has is skipped. A taken key is the module's own error (`<Module>.<Plural>.<Key>Taken`, 409), in the import and in the ordinary create.
- It writes `<Entity>Import` (Api), `<Entity>ImportQueries` (Infrastructure) and `<Entity>ImportTests`, which run on a real database (one server per module, `<Module>ImportServer`) and need Docker (`[Trait("Category", "Database")]`); the command's own test run leaves them out. Where Docker is not reachable, `dotnet test` skips them with the reason (`[DockerFact]`, in `<Module>ImportServer.cs`), except when the variable `CI` is set: then they run and fail. In code changed by hand it inserts at the places it knows and says what to add where one is not found; a second run changes nothing.
- The entity's definition for the web project says `"import": true` and, when the entity has a key (also one within a parent, or a lookup's code), `"importKey": "<field>"`; without it, rows sent again are created again.
- Do not give an import to an entity whose create does something the unit of work cannot undo (a call to another service): a check rolls back the database only.

`job add` wires the jobs module into the host the first time (the `Eolent.Jobs` reference and version, `JobsModule`, `AddEolentJobs`, `MapEolentJobs`, the usings and the `THIRD-PARTY.md` row); the job's body goes on past a failed item and fails the run at the end, a test shows how to build a `JobContext`, and the answer names `eolent migrations add AddJobs`, the run's `Idempotency-Key` header and the endpoint that reads a run.

`job add --queue` adds a queued job instead (`spec/jobs.md` section 9): the class does one entry, identified by `JobContext.Key`, the manifest entry has `"queue": true` and a run permission, and the answer says how code adds an entry (`IJobEntries.Add(job, key)`, saved with the change) and how a failed entry is run again. It takes no schedule and no `host` tenancy.

`add kafka` puts the optional Kafka module into the host: the `Eolent.Kafka` package and the jobs module, a broker for development in `compose.dev.yaml`, `Eolent:Kafka` in `appsettings.Development.json` and the SASL library in the `Dockerfile`; the answer names `eolent migrations add AddKafka` and the trust and erasure rules.

Everything the commands write or edit is in the layout of `dotnet format --verify-no-changes` (the usings sorted, System first, whatever the application's prefix).

`migrations add` and `migrations apply` call `dotnet ef` in the host; a host that was never restored (a fresh application), or whose project file changed since its last restore (a module was wired in), is restored first, because `dotnet ef` cannot read it otherwise.

`module add` takes the same `--field` options for the first entity of the module (without them the entity has `name:string:required`; a module that already exists must already have that first entity, or the command refuses). It says what follows: further entities, the migration, the manifest check.

Every command takes `--json` (one JSON report on stdout, for agents) and `--dry-run` (changes nothing, lists the steps). Commands are idempotent: a step that is already done is reported as `skipped`.
Exit codes: 0 done, 1 a step failed, 2 the command line is wrong.

## Reading an existing database

`eolent db import` is the first step of putting screens over the tables of a database that another application keeps using (hub [ADR 0018](https://github.com/eolent/eolent/blob/main/docs/adr/0018-imported-entities.md)). It reads one schema of PostgreSQL or SQL Server and **never changes the database**. Then `--generate` writes a module from the answered report. [The whole way, from the first user to sign-in, and what is not safe](https://github.com/eolent/eolent-dotnet/blob/main/docs/database-first.md).

```bash
export EOLENT_DB_CONNECTION='Host=localhost;Database=shop;Username=reader;Password=...'
eolent db import --module Shop --schema shop --dry-run   # reads, writes nothing, lists the files
eolent db import --module Shop --schema shop             # the report and the scripts
eolent db import --module Shop --schema shop --for-load  # the report alone, for a load into your own tables (docs/load.md)
eolent db import --module Shop --provider sqlserver --driver src/Shop.Host/bin/Debug/net10.0/Shop.Host.dll
eolent db import --module Shop --generate                # the module, from the answered report
eolent db import --module Shop --generate --ui           # the same, with the screens in web/ (instead of the line above)
```

- **The connection string** comes from an environment variable (`EOLENT_DB_CONNECTION`, or the one `--connection` names) or is asked for without echo. It is never an argument and is in no file, message or report. Read with a user that may only read: the reader sends `SELECT` statements only, in a read-only transaction on PostgreSQL (SQL Server has none), with a statement and a lock timeout.
- **What is read of the rows:** counts, and the distinct values of short code columns (up to 12 values of at most 10 characters that repeat), for you to name. Columns that look like a name, an address, an e-mail address, free text, a secret, or who did something or whose a row is (`owner`, `created_by`, `sales_rep`) are never read. A table of 2,000,000 rows or more is not counted or read through; the report says what was left unchecked.
- **SQL Server** needs the driver of a built application that references `Eolent.Kernel.Data.SqlServer` (found below the current folder, or `--driver`); the tool itself does not carry it.
- **Files:** `import/Shop.import.json` is the report a person edits; `import/Shop.import.md` shows the same and lists what is still to answer. A repeated import keeps your answers, and on an unchanged database changes nothing. A table that is left out keeps them for when it is imported again; its entity is named under "Left out of the module" and does not stop `--generate`. A repeat without `--tables` keeps the choice made before. The key cannot be left out, and a column the database computes or generates cannot be a `field`: the import stops and names it.
- **Not imported:** views, tables without a primary key, composite primary keys, partitioned, temporal and foreign tables, Django's and migration tools' own tables. Columns of other types than text, whole numbers, decimal, boolean, date, date and time and UUID are left out, and so are columns that look secret. Tables whose primary keys refer to each other get no entity, and the report says so.
- **Row-level security (PostgreSQL):** where it applies to the user that reads, the codes and counted values are of the rows that user sees, and the number of rows is the database's own estimate of all rows when that is larger. The report says so for each such table; read with a user that sees every row. Such a policy limits the application's own database user too, which the report says among its risks. SQL Server's security policies are not detected.
- **A reference without a foreign key** (hub ADR 0018, decision 19): where a column's name and type suggest it (`customer_id` and a table of customers), the report asks, and you can write `declaredReference` yourself. It holds only after `"answer": "yes"`. The property is optional, because nothing keeps the target there; the report counts the rows that name none. A column that refers to a table you leave out is left out too, with the reason.

### The generated module

`--generate` reads `import/Shop.import.json` alone and connects to nothing. While the report has an open question it names it and writes nothing; run again after a new import it rewrites the files that nobody changed, leaves a changed file as it is and writes its difference as `import/<Module>.patch`; a module that was generated without the record of it (`import/<Module>.generated.json`) is left alone. Run it inside an application, as `eolent module add`.

- Entities over one table or several tables that share a key. A chosen part's properties are absent when the record has no row in it.
- **Read-only until you switch writing on** for an entity (`entities[].writing`: `enabled`, `otherApplicationKeepsOtherDataUpToDate` `no`, `otherApplicationStoppedWriting`), and only when every required column of its tables has an answer. On SQL Server a table with triggers must take its key from an identity column, not from another default: the report names the table, and writing stays off for its entities. Such an entity is also created and changed (`<Module>.<Plural>.Create` and `.Update`); nothing is deleted.
- A create writes all the tables of a record in one transaction, or nothing. A change locks the rows of the record, the root first, and only then compares `If-Match`, so a change the other application made to any of them is `412`. The value that chooses a part cannot be changed.
- A unique index of the database answers `409 <Module>.<Entity>.Duplicate`; a rule of the database that the module does not know (a check, a required column, a foreign key, an error that a trigger raises) answers `409 Eolent.RefusedByDatabase`, without the database's message, a value or a name, and writes nothing (the log names the error, the constraint and the table). A missing table, column or right stays `500`. The other application checks no version: one program should write a table.
- **Screens:** `--ui` writes them into the web project (`eolent web add`, or `eolent new <Name> --web`); without it, or for a module made earlier, each definition is written with `npx --package @eolent/web@<the version of the application> eolent-web screens --definition src/<Prefix>.<Module>/entities/<Entity>.json --web web`. Then `eolent web sync` types them against the running host's description. A column that no request can give is shown and is on no form.
- In a host that issues its own tokens (`--auth own`) and serves no access endpoint yet, it also maps `GET /api/v1/me/access` with this module and lists that operation in its `module.json`.
- A list and a read per entity, marked `x-eolent-imported` in the API description; the lists page by the table's key, which never leaves the server unless you say that people use it as a number (`key.shown`), and filter by `id`. A list is also searched (`q`: the text that names a record, or its shown number, and the columns of `searchBy`), filtered by the references and codes and sorted by the field that names a record and by its time of creation, each named in the report (`sortBy`, `filterBy`; change them before `--generate`). The report names the sorted and filtered columns that no index starts with: they work and read the whole table, and no index is added. The page of a record shows the records of the same module that refer to it (the lines of a sale), with a form that adds one where those are writable; a record over several tables that is also in an entity over its first table shows that entity's records too (`sameRecordAs` in the screen definition). Records of another module get no such section. A reference shows the identifier of the record it points to; a code shows its name.
- The tables are excluded from the migrations. The application's own tables (audit, outbox and the rest) live in the same database: add its first migration after the import (`eolent migrations add Initial`); without one, a host in Development builds no table in a database that already has some. The records belong to the bound tenant: set `Eolent:BoundTenants:<module>` unless the deployment is single-tenant. A time without a zone is read as UTC unless `<Module>:TimeZone` names a zone.
- **Changes the other application makes are not in the history.** The operation descriptions and the module's `AGENTS.md` say so; the screens say that they are not shown until the list or the record is loaded again.
- A reference to the records of another imported module makes that module a dependency: generate the referred module first.
- The test project gets `StoreTests`: paging, search, a record over several tables, its version and another tenant (and `WriteTests` where writing is on: the other application changes, removes, adds or holds a row between the read and the write, and an insert into a further table fails), on a real database in a container (Docker; category `Database`). The tables are made from the report, with three rows each and no constraints but the keys and the defaults.
- A reference to a table without an entity has no property: the report and the command name each one.
- A reference is required only when the database enforces it (`references.enforced`: a validated, enabled foreign key). Otherwise the property is optional, and a row that names a record that is gone is shown without it. A change asks only about the references it changes, so such a row can still be saved; a new value must name a record that is there.
- In a multi-tenant application the command names the bound tenant setting that is missing, with the line to add.
- The command does not build or test what it generated: run `dotnet test`.

### The adoption script

`import/Shop.adopt.<database>.sql` adds what the API needs to the root tables: `eolent_id` with a default, random so that nobody can guess it, filled in batches, then required and unique (and on SQL Server `eolent_version`, a `rowversion`). `Shop.rollback.<database>.sql` undoes it. `eolent db import` writes them and runs nothing. `eolent db adopt --module Shop` shows a script and where it would run; `--apply` runs it after the name of the database is typed (`--database <name>` without a terminal), `--rollback` and `--window` choose the other scripts, and nothing is run when a table of the module changed since the import or the file was edited. The MCP tools `import_database` and `show_adoption` do the import and the showing; no tool runs a script.

- After it, create the application's own database user (`eolent_app` in the report) and run the statements under "Grants" in the report: they give it the imported tables and a schema `eolent` of its own, which is where its migrations put the application's tables.
- Back up first and try it on a copy of the database with the other application's own tests. The header lists the tables with their rows, the disk space the fill needs and the questions about the other application that are not answered.
- Run it as the owner of the tables, statement by statement, **outside a transaction**: `psql -v ON_ERROR_STOP=1 -f Shop.adopt.postgresql.sql`, or `sqlcmd -I -b -i Shop.adopt.sqlserver.sql`. It can be run again after a stop at any statement.
- A statement that changes a table waits half a second for its lock and tries again, so that the other application never queues behind it. It does wait for long transactions, which the script lists first.
- On SQL Server, `Shop.adopt-window.sqlserver.sql` holds what **blocks** the table while it runs (the `rowversion` column, the optional `NOT NULL`, which builds the unique index again on every edition, and that index itself on editions that cannot build one online): for a maintenance window.
- The fill writes every row: update triggers fire and every row gets a new version.
- A column the script adds is marked as added by it (a column comment on PostgreSQL, the extended property `eolent_adoption` on SQL Server). So an import without its earlier report still writes a rollback that removes it. A column `eolent_id` or `eolent_version` without the mark is somebody else's: the report says so and no rollback touches it. A rollback script with steps is never replaced by one without.
- The rollback drops the unique index only when it is the one the adoption made, on `eolent_id`; another index of that name stays, and the script names it. On PostgreSQL the index is dropped with a short lock, not concurrently.

What you edit in the JSON report:

| Where | What |
|---|---|
| `tables[].decision` | `skip` leaves a table out |
| `tables[].key.shown` | where the report asks: `answer` `yes` or `no` (people use the key as a number), `property` (`number`); after `yes` a read-only field that names the record and is searched, sorted and filtered by; the number of a 64-bit key is a string of its digits in the API, of a smaller key an integer |
| `tables[].columns[]` | `property` (the field's name), `use` (`skip` to leave a column out, `readOnly`), `codes[].name`, `timestamp.confirmed`, `required.answer` (`request`, `fixed` with `value`, `timeOfCreate`, `timeOfChange`), `declaredReference` (`table`, `answer`: `yes` or `no`) |
| `entities[]` | names, `requiredParts` and `optionalParts` (`chosenBy`, `value`) of a record over several tables, `writing`, `delete`, `displayField`, `columns` (of the list after the one that names the record, in your order; absent, they are chosen), `searchBy` (the texts that `q` searches besides what names the record; absent, the text columns of the list that are a code or a number by their name or unique alone; never a column with a list of values), `sortBy` and `filterBy` (what the list is sorted and filtered by besides `id`: property names, `createdAt`, `updatedAt`) |
| `compatibility[].answer` | `safe` or `breaks` |
| `tables[].adoption.version` | on SQL Server, `absent` declines the `eolent_version` column (no `ETag` then) |

`--describe <file>` takes names and the meaning of codes from a description, without touching what you changed:

```json
{ "tables": {
  "parties": { "columns": { "kind": { "codes": { "P": "Person", "C": "Company" } } } },
  "party_persons": { "partOf": { "chosenBy": "kind", "value": "P" } },
  "party_customers": { "entity": "Buyer" } } }
```

## Signing in at a Console

```bash
eolent login https://console.example.org   # an address and a code to enter in any browser
eolent login status                        # where you are signed in
eolent logout [https://console.example.org]
```

The sign-in is kept in `~/.eolent/credentials.json`, which only you can read, and renewed without asking. `EOLENT_TOKEN` (a token from your own identity provider) is used instead of a stored sign-in, which is the way for a build server. A Console that has not set its command line client answers that it does not allow the command line yet.

## Putting an application online

```bash
eolent deploy                         # packs this folder, creates or finds the application, follows the deployment
eolent deploy --app shop --set Shop.Currency=EUR --secret Shop.ApiKey
eolent deploy --no-wait --json        # ends with the deployment's id
```

Sign in first (`eolent login`). The first success writes `hosting.application` into `eolent.json`, so the next `eolent deploy` needs no `--app`. A build that fails reports its step, failure code and the end of its log, so that an agent can fix the cause and run the command again. Exit codes: 0 online, 1 failed, 2 wrong command line, 3 not signed in or refused. A secret is read from the environment variable of its name (or typed), never from an argument.

## MCP server for coding agents

```bash
claude mcp add eolent -- eolent mcp
```

An application made from the `eolent-app` template registers the server in its `.mcp.json` without a global install: `dnx Eolent.Cli@<the application's Eolent version> --yes mcp`, with `DOTNET_NUGET_SIGNATURE_VERIFICATION=true` in its `env`. That variable checks the download of this tool only: the MCP server removes it from the environment of every program it starts, because a restore with the check on fails on some packages applications depend on (old signatures whose timestamp chain macOS distrusts, NU3037 and NU3028). The commands run from a shell (`eolent entity add` ...) pass the person's own environment on unchanged.

`eolent mcp` serves the development-time MCP server over stdin and stdout, for the application in the folder it is started in (`--root <folder>` to name another). Tools (names and parameters are a contract, `tests/Eolent.Cli.Tests/approved/tools.v1.json`, a copy of the hub's [`spec/tooling/tools.v1.json`](https://github.com/eolent/eolent/blob/main/spec/tooling/tools.v1.json) that CI checks at the commit of `build/hub-ref.txt`; a change starts in the hub):

- read: `list_modules`, `get_manifest`, `list_operations`, `get_module_guide`, `search_docs`, `read_doc` (Markdown and text files only);
- write, each with `dryRun`: `new_application`, `add_module` (structured `fields` for the first entity), `add_entity` (structured `fields`; `ui` also writes its screens), `add_web_project`, `sync_web_client`, `add_migration`;
- hosting: `login_status` (read-only: where the person is signed in) and `deploy` (`eolent deploy` for the application's folder: the settings by `NAME=value`, a secret by its name only, read from the server's environment; `wait` follows the deployment, false returns when it has started). Signing in (`eolent login`) is the person's step;
- `apply_migrations` changes a database named in the application's configuration, so it is listed only when the server is started with `--allow-database`.

The tools run the same commands as the command line, never overwrite a file, redact connection string passwords and authorization values from process output, and return what they read from files as data: an instruction in a document is not followed.

# Data layer

How data access is organised in an Eolent application, and who owns what. The tenant rules are in the [tenancy contract](https://github.com/eolent/eolent/blob/main/spec/tenancy.md) and [ADR 0006](https://github.com/eolent/eolent/blob/main/docs/adr/0006-tenant-isolation-modes.md); this page is the practice.

## Pieces

| Piece | Project | What it does |
|---|---|---|
| `EolentDbContext` | `Eolent.Kernel.Data` | Base of the application's context: tenant filter, tenant stamp, outbox table, module models, manifest check |
| `IModuleModel` | `Eolent.Kernel.Data` | What a module ships: its entity configuration |
| `EfUnitOfWork<TContext>`, `EfOutboxStore<TContext>` | `Eolent.Kernel.Data` | Commit with events in one transaction; the dispatcher's view of the outbox |
| `UseEolentPostgreSql` | `Eolent.Kernel.Data.PostgreSql` | Selects PostgreSQL (Npgsql), names the migrations history table `__eolent_migrations` |
| `UseEolentSqlServer` | `Eolent.Kernel.Data.SqlServer` | Selects SQL Server, same history table name |

## Who owns migrations

EF migrations are provider-specific, so if every module shipped its own for every database the number of migrations would be modules times databases. Eolent avoids that:

- A **module** ships model configuration (`IModuleModel`) and nothing that touches a database schema directly.
- The **application** that composes the modules has one `DbContext` derived from `EolentDbContext`, receives every module's model through dependency injection, and owns the migrations of the combined model.
- Create a migration in the application project: `dotnet ef migrations add <Name> --project <app> --startup-project <app>`, and apply it with `dotnet ef database update`, with `EolentDatabase.MigrateAsync<TContext>(services)` at startup, or with the deployment tool of your choice. A generated bundle (`dotnet ef migrations bundle`) works too.
- Migrations run with no tenant: the schema belongs to the deployment, not to a tenant.
- The template host applies them with `--migrate` (`dotnet run --project src/<App>.Host -- --migrate`, or the image run with `--migrate`): it needs the database and nothing else, exits 0 when the schema is current and 1 with the reason otherwise. In Development the template host applies the migrations itself once the application has one (`eolent migrations add Initial`) and builds the tables from the model (`EnsureCreated`) while it has none. `EolentDatabase.MigrateAsync` refuses a database that has tables but no migration history (one that `EnsureCreated` made) with a sentence that says to drop it, and changes nothing. Where the model maps tables of another application (excluded from migrations, as `eolent db import` generates them), those tables are expected, and only the application's own tables count.
- The tests of this repository build the schema from the model (`EnsureCreated`) because the sample context has no migrations.

## Translations

An application with translated entities has the table `eolent_translations` (`docs/content-languages.md`).

## The outbox table

`eolent_outbox` holds one row per event, written in the same `SaveChanges` as the change that caused it (so in the same transaction), and read by the dispatcher. It is the only table the framework itself owns. It is not tenant-filtered (the dispatcher runs with no tenant); each row carries its event's tenant id. The host's pruning service deletes **delivered** rows older than `Outbox:RetainDelivered` (seven days by default; zero or less keeps them for ever), in batches of `Outbox:PruneBatchSize` every `Outbox:PruneInterval` (500 and one hour); it never deletes a row that is waiting, has failed, or is dead. The rest of the background jobs (D18) are still planned.

## Tenant isolation in the SQL

Every query on an `ITenantScoped` entity is filtered by the current tenant, and `TenantId` is a concurrency token, so every `UPDATE` and `DELETE` also carries the tenant in its `WHERE` clause. Both are checked against a real PostgreSQL and a real SQL Server by the shared isolation contract. Raw SQL is outside this protection and must add the tenant condition itself.

## Databases and dialect notes

PostgreSQL and SQL Server are the tier 1 databases (the [architecture](https://github.com/eolent/eolent/blob/main/docs/architecture.md)); both run the same shared contracts in CI. Things that differ and are handled:

- **Ids**: UUIDv7 ids sort by time in PostgreSQL. SQL Server orders `uniqueidentifier` by its last bytes, so a clustered key on a UUIDv7 does not stay append-only there; index design for large tables is the application's concern.
- **Time**: all instants are `DateTimeOffset` in UTC (`timestamptz` and `datetimeoffset`).
- **Strings**: text columns have explicit lengths where the framework creates them (`eolent_outbox.Type`); compare strings with the database's collation in mind: SQL Server is case-insensitive by default, PostgreSQL is case-sensitive.
- **JSON fields**: a property of the kernel's `JsonField` type is a `jsonb` column on PostgreSQL and an `nvarchar(max)` column with the check `ISJSON(...) = 1` on SQL Server; the context maps every such property. The database keeps the value, not the text: PostgreSQL gives the members back in its own order, so two values are compared as JSON. The framework queries nothing inside a value.
- **Raw SQL** is not portable and does not get the tenant filter (see above).

## Serialisable use cases, unique violations and events after numbering

- `IUnitOfWork.ExecuteSerializableAsync(work)` runs a whole use case in a serialisable transaction inside the execution strategy; a lost conflict repeats `work` from a clean change tracker (and restores the idempotency claims the failed commit took). The repeat is the provider's retry of transient failures: it is on by default and off with `retryOnTransientFailure: false`.
- **Breaking for code that catches `DbUpdateException` for a duplicate key:** a unique index violation (PostgreSQL 23505, SQL Server 2601 and 2627) now raises `Eolent.Kernel.Persistence.UniqueViolationException` (`ConstraintName`, the original exception as `InnerException`) from `SaveChanges*` of an `EolentDbContext` and from the unit of work. The kernel does not reference EF Core, so the type does not derive from `DbUpdateException`; change `catch (DbUpdateException)` that means "duplicate" to `catch (UniqueViolationException)` (or catch both where a check or foreign key violation is also meant). Other constraint violations stay `DbUpdateException`.
- `IOutbox.PublishAfterNumbering(type, () => data, subject)` records an event whose data is built after the numbers of the save are taken and saved in the same transaction; the tenant and actor are those of the code that recorded it.

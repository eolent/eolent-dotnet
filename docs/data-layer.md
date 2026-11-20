# Data layer

How data access is organised in an Eolent application, and who owns what. The tenant rules are in the [tenancy contract](https://github.com/eolent/eolent/blob/main/spec/tenancy.md) and [ADR 0006](https://github.com/eolent/eolent/blob/main/docs/adr/0006-tenant-isolation-modes.md); this page is the practice.

## Pieces

| Piece | Project | What it does |
|---|---|---|
| `EolentDbContext` | `Eolent.Kernel.Data` | Base of the application's context: tenant filter, tenant stamp, outbox table, module models, manifest check |
| `IModuleModel` | `Eolent.Kernel.Data` | What a module ships: its entity configuration |
| `EfUnitOfWork<TContext>`, `EfOutboxStore<TContext>` | `Eolent.Kernel.Data` | Commit with events in one transaction; the dispatcher's view of the outbox |
| `UseEolentPostgreSql` | `Eolent.Kernel.Data.PostgreSql` | Selects PostgreSQL (Npgsql), names the migrations history table `__eolent_migrations` |

## Who owns migrations

EF migrations are provider-specific, so if every module shipped its own for every database the number of migrations would be modules times databases. Eolent avoids that:

- A **module** ships model configuration (`IModuleModel`) and nothing that touches a database schema directly.
- The **application** that composes the modules has one `DbContext` derived from `EolentDbContext`, receives every module's model through dependency injection, and owns the migrations of the combined model.
- Create a migration in the application project: `dotnet ef migrations add <Name> --project <app> --startup-project <app>`, and apply it with `dotnet ef database update`, with `EolentDatabase.MigrateAsync<TContext>(services)` at startup, or with the deployment tool of your choice. A generated bundle (`dotnet ef migrations bundle`) works too.
- Migrations run with no tenant: the schema belongs to the deployment, not to a tenant.
- The tests of this repository build the schema from the model (`EnsureCreated`) because the sample context has no migrations.

## The outbox table

`eolent_outbox` holds one row per event, written in the same `SaveChanges` as the change that caused it (so in the same transaction), and read by the dispatcher. It is the only table the framework itself owns. It is not tenant-filtered (the dispatcher runs with no tenant); each row carries its event's tenant id. Rows are never deleted by the framework: delivered rows can be pruned by a job (planned with the background jobs, D18).

## Tenant isolation in the SQL

Every query on an `ITenantScoped` entity is filtered by the current tenant, and `TenantId` is a concurrency token, so every `UPDATE` and `DELETE` also carries the tenant in its `WHERE` clause. Both are checked against a real PostgreSQL by the shared isolation contract. Raw SQL is outside this protection and must add the tenant condition itself.

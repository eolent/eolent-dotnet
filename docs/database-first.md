# Screens over an existing database, from start to end

For a database that another application keeps using: Eolent reads it, you answer what the database cannot say, and you get screens with sign-in and permissions over its tables. The other application goes on unchanged. What each command does in detail is in the [command line's reference](../src/Eolent.Cli/README.md#reading-an-existing-database); the rules are hub [ADR 0018](https://github.com/eolent/eolent/blob/main/docs/adr/0018-imported-entities.md). You need the templates, the command line and `dotnet-ef` ([README](../README.md#try-it)), Docker for the database tests and Node for the screens. The examples use PostgreSQL, a schema `shop` and an application `Shop`.

## What is not safe

Read this before you switch writing on.

- **Both applications writing the same record.** Eolent refuses to save over a change made since the record was read (`412`). The other application checks nothing: a form it opened before your change saves over it, silently. Let one program write a table.
- **Business rules stay in the other application.** Eolent knows the constraints of the database, not the checks, the calculations and the follow-up writes (totals, stock, e-mails) of the other application's code. Switch writing on only for a table where a plain insert or update is all the other application would do, too.
- **No history of the other application's changes.** The audit log holds what was done through Eolent only.
- **Nothing is deleted** through Eolent unless you switch delete on for an entity (`delete`, only where writing is on). A delete removes the record from all its tables for good: the database's foreign keys can refuse it (`409`), and it does not know what else the other application does when it deletes.
- A list and a record show the database as it was when they were loaded.

## 1. A user that may only read

As the owner of the database:

```sql
CREATE ROLE reader LOGIN PASSWORD '<a password>';
GRANT USAGE ON SCHEMA shop TO reader;
GRANT SELECT ON ALL TABLES IN SCHEMA shop TO reader;
```

On SQL Server: a login and a user with `GRANT SELECT, VIEW DEFINITION ON SCHEMA::shop TO reader;`.

## 2. The application and the import

```bash
eolent new Shop --auth own --web
cd Shop
read -rs EOLENT_DB_CONNECTION && export EOLENT_DB_CONNECTION   # Host=..;Database=..;Username=reader;Password=..  (or set nothing: the command asks)
eolent db import --module Sales --schema shop --tables customers,orders,order_lines
```

The import changes nothing in the database. It writes `import/Sales.import.json` (the report you edit), `import/Sales.import.md` (the same to read, with what is still to answer) and the adoption and rollback scripts. Take the tables of one area into one module; a module that refers to another is generated after it.

On SQL Server the host must use it too: add the package `Eolent.Kernel.Data.SqlServer`, replace `UseEolentPostgreSql` with `UseEolentSqlServer` in `Program.cs`, build, and pass `--provider sqlserver` to the import ([data layer](data-layer.md)).

## 3. Answers

Edit `import/Sales.import.json` and run the same `db import` again until it says the report is ready: names of tables and fields, the meaning of codes, which columns hold the time of create and of change, what each list is sorted and filtered by (`sortBy`, `filterBy`; the report names the columns among them that have no index, and none is added), the required columns of a table you want to write, and `compatibility[].answer`. **Every entity is read-only until you switch its `writing` on.**

Six answers change what people see on the screens:

- **What things are called** (`labels`). The column names of another application rarely read well. The report proposes a label for each entity and field, and you correct them there: `labels.entities.<Entity>.one` and `many`, `labels.fields["<table>.<column>"]`. Any text in your language; nothing is translated, and where the names are not English (`labels.language`: `other`) no plural is made. A coding agent can write them for you to check. A repeated import keeps what you changed; the rest follows the names file and the database (`labels.given` is Eolent's note of what they said: leave it).
- **What names a record** (`entities[].displayField`). The import suggests a name, then a description, then a code. Where it took the code and a text says it better, write the text: `"displayField": "description"`.
- **A code without a name** stays a code on the screens (`I`, `O`). The import cannot know what it means: write it beside the value, `"codes": [{ "value": "I", "name": "Invoiced" }, { "value": "O", "name": "Open" }]`, or take the names from a `--describe` file.
- **A number that people use**, such as an order number that is the table's key: where no field names a record, the report asks, and `"shown": { "answer": "yes", "property": "number" }` under the table's `key` shows it as a read-only field that names the record and is searched, sorted and filtered by. Without yes the key stays on the server. A running number tells whoever reads it how many records there are.
- **The columns of a list** (`entities[].columns`). Chosen for you: a code of the record, then references with a name, codes and states, amounts and dates. To choose yourself, write the property names in your order, for example `["customerId", "status", "total"]`. A list has a filter only on a column that it shows.
- **What the search box finds** (`entities[].searchBy`). It searches what names a record and, chosen for you, the columns of the list that are a code or a number by their name (`code`, `codigo`, `number`, `sku`) or unique alone; never a number of a person or of their money, and never a column with a list of values (filter by it). Write the property names to choose yourself. A search for a part of a text reads the whole table, also with an ordinary index; the report names the searched columns of large tables that have none. What is typed goes into the address of the request, which servers log.

The [table of what you can edit](../src/Eolent.Cli/README.md#the-adoption-script) lists all of them.

## 4. The module and its screens

```bash
eolent db import --module Sales --generate --ui
dotnet build
dotnet test      # needs Docker for the database tests
```

This writes the module, its tests and its screens, registers it in the host, and in a host with its own tokens maps `GET /api/v1/me/access` with its operation in the module's manifest.

The page of a record shows the records of the same module that refer to it, such as the lines of a sale. Records of another module are not listed there. So to see the orders on the customer's page, import `customers` and `orders` into one module (name both in `--tables`); a module that is made is not merged with another later.

## 5. The adoption script

`import/Sales.adopt.postgresql.sql` adds the columns `eolent_id` (and on SQL Server `eolent_version`) that the API needs. Read it, back up the database, try it on a copy with the other application's own tests, then run it as the owner of the tables, outside a transaction:

```bash
psql -v ON_ERROR_STOP=1 -f import/Sales.adopt.postgresql.sql     # sqlcmd -I -b -i ... on SQL Server
```

`Sales.rollback.postgresql.sql` takes it back.

`eolent` can run the same scripts for you. `eolent db adopt --module Sales` shows the statements and the server and database they would run on; with `--apply` it runs them after you type the name of the database (`--database <name>` where there is no terminal). Set the connection variable to the owner of the tables for it. `--rollback` takes it back, and `--window` runs what SQL Server can only add while nobody writes. It runs nothing when a table of the module has changed since the import or the file was edited, and records what it ran in `import/Sales.applied.json`.

## 6. The application's database user

Create it, then run the statements under **Grants** in `import/Sales.import.md`: they give it the imported tables and a schema `eolent` of its own for the application's tables, so nothing of yours is mixed into the other application's schema.

```sql
CREATE ROLE eolent_app LOGIN PASSWORD '<another password>';
```

## 7. The application's own tables

```bash
read -rs APP_CONNECTION && export APP_CONNECTION                 # Username=eolent_app
export ASPNETCORE_ENVIRONMENT=Development                        # local only; a deployment sets Tokens__SigningKey instead
eolent migrations add Initial
dotnet run --project src/Shop.Host -- --migrate
```

## 8. Sign-in

Signing in needs code of yours: the import and the generator write none. The accounts and the login are your application's own ([web project](../templates/eolent-app/content/docs/agents/web-project.md)). To try the screens, add this to `src/Shop.Host/Program.cs` before `app.MapEolentOpenApi`. It works in Development only and knows one account, the administrator that `appsettings.Development.json` lists:

```csharp
if (app.Environment.IsDevelopment())
{
    app.MapPost("/api/v1/login", (LoginRequest request, IOwnTokenIssuer issuer, IConfiguration configuration) =>
        configuration["TRIAL_PASSWORD"] is { Length: > 0 } password && request.Email == "admin@example.com" && request.Password == password
            ? Results.Ok(new { token = issuer.Issue(Guid.Parse("11111111-1111-4111-8111-111111111111"), null) })
            : Results.Problem(statusCode: 401, title: "Unknown e-mail or password"));
}
```

with `internal sealed record LoginRequest(string Email, string Password);` at the end of the file and `using Microsoft.AspNetCore.Http;` at the top. Before anybody else uses the application, replace it with your own accounts, hashed passwords and a limit on attempts, and an `IGrantStore` that says who may do what.

## 9. Run it

```bash
(cd web && npm install)                                # before `web sync`, which uses what it installs
eolent web sync                                        # types the web project's client; needs no running host
export TRIAL_PASSWORD='<choose one>'
ASPNETCORE_URLS=http://localhost:5080 dotnet run --project src/Shop.Host
```

and in another terminal:

```bash
cd web
EOLENT_API_URL=http://localhost:5080 npm run dev       # http://localhost:5173
```

The host's default port is 5000, which macOS uses for AirPlay; hence `5080` here.

## Later

- A new column or table in the other application's database is not picked up by itself. Run the same `db import` again: it keeps your answers and writes what changed to `import/Sales.changes.md`, and it ends with an error when the generated code would fail on it. Then `db import --module Sales --generate` again: a file that nobody changed is written anew; a file that you changed is left as it is, and the difference is written to `import/Sales.patch` for you to apply (`git apply import/Sales.patch`). Then run the new adoption script.
- Restrict what people see with permissions: `<Module>.<Plural>.Read`, and `.Create` and `.Update` where writing is on, and `.Delete` where delete is on.

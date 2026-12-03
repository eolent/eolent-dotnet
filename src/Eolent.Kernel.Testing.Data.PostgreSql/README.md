# Eolent.Kernel.Testing.Data.PostgreSql

**For tests only. Never for production.**

A real PostgreSQL server in Docker (Testcontainers) for the data tests of an Eolent module. There is one server per test run and a database of its own per test, and the schema is built from your model. Docker must be running.

```csharp
public sealed class PostgreSqlFixture : IAsyncLifetime
{
    private readonly PostgreSqlTestServer _server = new();

    public Task InitializeAsync() => _server.StartAsync();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    public string ConnectionString(string test) => _server.Database(test, connectionString =>
    {
        var options = new DbContextOptionsBuilder<AppContext>().UseEolentPostgreSql(connectionString).Options;
        // AppContext derives from EolentDbContext; give it the model of every module the tests need, for example new PartiesModel().
        using var context = new AppContext(options, new AmbientTenantContext(), null, [new PartiesModel(), new InvoicingModel()]);
        context.Database.EnsureCreated();
    });
}
```

- `Database(name, createSchema)` creates the database on the first call for that name and calls `createSchema` once.
- `EmptyDatabase(name)` gives a database with nothing in it.
- The server allows 400 connections and every database has a small pool, so many tests can run side by side.

The package is a NuGet development dependency (`PrivateAssets=all` for the project that references it). It is published so that add-on modules, which live in repositories of their own (hub ADR 0013), test on the same server as the kernel. Licence: Apache-2.0.

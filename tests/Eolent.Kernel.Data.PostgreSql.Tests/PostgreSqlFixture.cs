using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using Eolent.Kernel.Data.Contract;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Eolent.Kernel.Data.PostgreSql.Tests;

/// <summary>One real PostgreSQL server (Docker, through Testcontainers) for all tests; each test gets its own database.</summary>
public sealed class PostgreSqlFixture : IAsyncLifetime
{
    // Every test has a database and a pool of its own and the test classes run side by side: the server's default of 100 connections is used up by the contract's concurrent tests.
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine").WithCommand("-c", "max_connections=400").Build();
    private readonly ConcurrentDictionary<string, bool> _created = new();

    public Task InitializeAsync() => _container.StartAsync();

    public async Task DisposeAsync() => await _container.DisposeAsync();

    /// <summary>The connection string of the database for <paramref name="name"/>; the database and the schema of the model are created on first use.</summary>
    public string ConnectionString(string name)
    {
        var database = "t" + name.Replace("-", string.Empty, StringComparison.Ordinal);
        _created.GetOrAdd(database, Create);
        // Every test has a database of its own and so a pool of its own: a small pool that gives idle connections back quickly keeps the many databases of one run under the server's limit of connections.
        return new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = database, MaxPoolSize = 10, ConnectionIdleLifetime = 2, ConnectionPruningInterval = 1 }.ConnectionString;
    }

    /// <summary>The connection string of an empty database (nothing created in it) for <paramref name="name"/>.</summary>
    public string EmptyConnectionString(string name)
    {
        var database = "e" + name.Replace("-", string.Empty, StringComparison.Ordinal);
        using (var admin = new NpgsqlConnection(_container.GetConnectionString()))
        {
            admin.Open();
            using var command = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin);
            command.ExecuteNonQuery();
        }

        return new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = database, MaxPoolSize = 10, ConnectionIdleLifetime = 2, ConnectionPruningInterval = 1 }.ConnectionString;
    }

    private bool Create(string database)
    {
        using (var admin = new NpgsqlConnection(_container.GetConnectionString()))
        {
            admin.Open();
            using var command = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin);
            command.ExecuteNonQuery();
        }

        // Migrations belong to the application; the tests build the schema from the model.
        var builder = new DbContextOptionsBuilder<BillingContext>();
        builder.UseEolentPostgreSql(new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = database }.ConnectionString);
        using var context = new BillingContext(builder.Options, new AmbientTenantContext(), null, [new Eolent.Audit.Infrastructure.AuditModel(), new Eolent.Parties.Infrastructure.PartiesModel(), new Eolent.Invoicing.Infrastructure.InvoicingModel(), new Eolent.Tenants.Infrastructure.TenantsModel(), new Eolent.Identity.Infrastructure.IdentityModel()]);
        context.Database.EnsureCreated();
        return true;
    }
}

[CollectionDefinition("postgresql")]
public sealed class PostgreSqlTestGroup : ICollectionFixture<PostgreSqlFixture>
{
}

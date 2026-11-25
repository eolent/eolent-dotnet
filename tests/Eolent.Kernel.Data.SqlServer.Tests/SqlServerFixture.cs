using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using Eolent.Kernel.Data.Contract;
using Eolent.Kernel.Tenants;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Testcontainers.MsSql;

namespace Eolent.Kernel.Data.SqlServer.Tests;

/// <summary>
/// One real SQL Server (Docker, through Testcontainers) for all tests; each test gets its own database. The container runs the
/// Developer edition of the Microsoft image, which the Testcontainers module starts with <c>ACCEPT_EULA=Y</c>: running these tests accepts
/// Microsoft's licence terms for that image, on the machine or CI runner that runs them.
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    private readonly MsSqlContainer _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
    private readonly ConcurrentDictionary<string, bool> _created = new();

    public Task InitializeAsync() => _container.StartAsync();

    public async Task DisposeAsync() => await _container.DisposeAsync();

    /// <summary>The connection string of the database for <paramref name="name"/>; the database and the schema of the model are created on first use.</summary>
    public string ConnectionString(string name)
    {
        var database = "t" + name.Replace("-", string.Empty, StringComparison.Ordinal);
        _created.GetOrAdd(database, Create);
        return For(database);
    }

    private string For(string database) => new SqlConnectionStringBuilder(_container.GetConnectionString()) { InitialCatalog = database }.ConnectionString;

    private bool Create(string database)
    {
        using (var admin = new SqlConnection(_container.GetConnectionString()))
        {
            admin.Open();
            using var command = new SqlCommand($"CREATE DATABASE [{database}]", admin);
            command.ExecuteNonQuery();
        }

        // Migrations belong to the application; the tests build the schema from the model.
        var builder = new DbContextOptionsBuilder<BillingContext>();
        builder.UseEolentSqlServer(For(database));
        using var context = new BillingContext(builder.Options, new AmbientTenantContext(), null, [new Eolent.Audit.Infrastructure.AuditModel(), new Eolent.Parties.Infrastructure.PartiesModel(), new Eolent.Invoicing.Infrastructure.InvoicingModel(), new Eolent.Tenants.Infrastructure.TenantsModel(), new Eolent.Identity.Infrastructure.IdentityModel()]);
        context.Database.EnsureCreated();
        return true;
    }
}

[CollectionDefinition("sqlserver")]
public sealed class SqlServerTestGroup : ICollectionFixture<SqlServerFixture>
{
}

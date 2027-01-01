using System;
using System.Threading.Tasks;
using Eolent.Kernel.Data.Contract;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing.Data.SqlServer;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data.SqlServer.Tests;

/// <summary>
/// One real SQL Server (Docker, through Testcontainers) for all tests; each test gets its own database. The server is the published test
/// package's (Eolent.Kernel.Testing.Data.SqlServer), so the add-on repositories use the same one. It runs the Developer edition of the
/// Microsoft image with <c>ACCEPT_EULA=Y</c>: running these tests accepts Microsoft's licence terms for that image, on the machine or CI
/// runner that runs them.
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime, IAsyncDisposable
{
    private readonly SqlServerTestServer _server = new();

    public Task InitializeAsync() => _server.StartAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    ValueTask IAsyncDisposable.DisposeAsync() => _server.DisposeAsync();

    /// <summary>The connection string of the database for <paramref name="name"/>; the database and the schema of the model are created on first use.</summary>
    public string ConnectionString(string name) => _server.Database(name, CreateSchema);

    /// <summary>The connection string of an empty database (nothing created in it) for <paramref name="name"/>.</summary>
    public string EmptyConnectionString(string name) => _server.EmptyDatabase(name);

    // Migrations belong to the application; the tests build the schema from the model.
    private static void CreateSchema(string connectionString)
    {
        var builder = new DbContextOptionsBuilder<BillingContext>();
        builder.UseEolentSqlServer(connectionString);
        using var context = new BillingContext(builder.Options, new AmbientTenantContext(), null, [new Eolent.Audit.Infrastructure.AuditModel(), new Eolent.Tenants.Infrastructure.TenantsModel(), new Eolent.Identity.Infrastructure.IdentityModel(), new Eolent.Jobs.Infrastructure.JobsModel(), new Eolent.Settings.Infrastructure.SettingsModel(), new Eolent.Settings.DataContract.SettingsDataContract.ProbeModel(), new Eolent.Webhooks.Infrastructure.WebhooksModel(), new Eolent.Mail.Infrastructure.MailModel(), new Eolent.Files.Infrastructure.FilesModel(), new Eolent.Kafka.KafkaModel()]);
        context.Database.EnsureCreated();
    }
}

[CollectionDefinition("sqlserver")]
public sealed class SqlServerTestGroup : ICollectionFixture<SqlServerFixture>
{
}

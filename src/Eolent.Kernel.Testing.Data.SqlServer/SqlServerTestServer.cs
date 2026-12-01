using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

namespace Eolent.Kernel.Testing.Data.SqlServer;

/// <summary>
/// One real SQL Server (Docker, through Testcontainers) for a test run, with a database of its own for each test. Wrap it in the fixture of
/// your test framework: start it once, ask <see cref="Database"/> for each test, dispose it at the end. For tests only.
/// </summary>
/// <remarks>
/// The container runs the Developer edition of Microsoft's image, which the Testcontainers module starts with <c>ACCEPT_EULA=Y</c>: running
/// these tests accepts Microsoft's licence terms for that image, on the machine or CI runner that runs them.
/// </remarks>
public sealed class SqlServerTestServer : IAsyncDisposable
{
    private readonly MsSqlContainer _container;
    private readonly ConcurrentDictionary<string, Lazy<bool>> _created = new(StringComparer.Ordinal);
    private int _disposed;

    /// <summary>A server from <paramref name="image"/>.</summary>
    public SqlServerTestServer(string image = "mcr.microsoft.com/mssql/server:2022-latest")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(image);
        _container = new MsSqlBuilder(image).Build();
    }

    /// <summary>The connection string of the server's default database, for administration.</summary>
    public string ServerConnectionString => _container.GetConnectionString();

    /// <summary>Starts the container.</summary>
    public Task StartAsync(CancellationToken cancellationToken = default) => _container.StartAsync(cancellationToken);

    /// <summary>
    /// The connection string of the database for <paramref name="name"/>. The database is created on the first call for that name, and
    /// <paramref name="createSchema"/> is called once with its connection string to build the schema (for example
    /// <c>new MyContext(options).Database.EnsureCreated()</c>: in tests the schema is built from the model, the application owns migrations).
    /// </summary>
    public string Database(string name, Action<string> createSchema)
    {
        ArgumentNullException.ThrowIfNull(createSchema);
        var database = "t" + Normalize(name);
        _ = _created.GetOrAdd(database, d => new Lazy<bool>(() =>
        {
            CreateDatabase(d);
            createSchema(For(d));
            return true;
        })).Value;
        return For(database);
    }

    /// <summary>The connection string of a new, empty database for <paramref name="name"/> (nothing is created in it).</summary>
    public string EmptyDatabase(string name)
    {
        var database = "e" + Normalize(name);
        CreateDatabase(database);
        return For(database);
    }

    /// <summary>Stops and removes the container. A second call does nothing.</summary>
    public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0 ? _container.DisposeAsync() : ValueTask.CompletedTask;

    private string For(string database) => new SqlConnectionStringBuilder(ServerConnectionString) { InitialCatalog = database }.ConnectionString;

    private void CreateDatabase(string database)
    {
        using var admin = new SqlConnection(ServerConnectionString);
        admin.Open();
        using var command = new SqlCommand($"CREATE DATABASE [{database}]", admin);
        command.ExecuteNonQuery();
    }

    private static string Normalize(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var cleaned = name.Replace("-", string.Empty, StringComparison.Ordinal);
        foreach (var c in cleaned)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
            {
                throw new ArgumentException("A database name has ASCII letters, digits, underscores and hyphens only.", nameof(name));
            }
        }

        return cleaned;
    }
}

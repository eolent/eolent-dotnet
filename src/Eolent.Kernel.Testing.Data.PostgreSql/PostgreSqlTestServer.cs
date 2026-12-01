using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Eolent.Kernel.Testing.Data.PostgreSql;

/// <summary>
/// One real PostgreSQL server (Docker, through Testcontainers) for a test run, with a database of its own for each test. Wrap it in the
/// fixture of your test framework: start it once, ask <see cref="Database"/> for each test, dispose it at the end. For tests only.
/// </summary>
public sealed class PostgreSqlTestServer : IAsyncDisposable
{
    private readonly PostgreSqlContainer _container;
    private readonly ConcurrentDictionary<string, Lazy<bool>> _created = new(StringComparer.Ordinal);
    private int _disposed;

    /// <summary>A server from <paramref name="image"/> that accepts <paramref name="maxConnections"/> connections.</summary>
    /// <remarks>
    /// Every test has a database and so a connection pool of its own, and test classes run side by side: the server's default of 100
    /// connections is used up quickly, hence the higher default.
    /// </remarks>
    public PostgreSqlTestServer(string image = "postgres:17-alpine", int maxConnections = 400)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(image);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConnections, 1);
        _container = new PostgreSqlBuilder(image).WithCommand("-c", $"max_connections={maxConnections}").Build();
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
        var database = DatabaseName("t", name);
        _ = _created.GetOrAdd(database, d => new Lazy<bool>(() =>
        {
            CreateDatabase(d);
            createSchema(For(d));
            return true;
        })).Value;
        return For(database);
    }

    /// <summary>
    /// The connection string of a new, empty database for <paramref name="name"/> (nothing is created in it). Each call creates the database,
    /// so a second call with the same name fails because the database exists: use a name of its own per call (for example a new GUID).
    /// </summary>
    public string EmptyDatabase(string name)
    {
        var database = DatabaseName("e", name);
        CreateDatabase(database);
        return For(database);
    }

    /// <summary>Stops and removes the container. A second call does nothing.</summary>
    public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0 ? _container.DisposeAsync() : ValueTask.CompletedTask;

    // A small pool that gives idle connections back quickly keeps the many databases of one run under the server's limit of connections.
    private string For(string database) => new NpgsqlConnectionStringBuilder(ServerConnectionString)
    {
        Database = database,
        MaxPoolSize = 10,
        ConnectionIdleLifetime = 2,
        ConnectionPruningInterval = 1,
    }.ConnectionString;

    private void CreateDatabase(string database)
    {
        using var admin = new NpgsqlConnection(ServerConnectionString);
        admin.Open();
        using var command = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin);
        command.ExecuteNonQuery();
    }

    // The longest database name the server keeps as it is: PostgreSQL truncates a longer identifier silently (NAMEDATALEN). A longer one keeps its start and ends with a hash of the whole
    // name, so two long names that share a start still get two databases, and the same name always gets the same database.
    private const int MaxDatabaseName = 63;

    private static string DatabaseName(string prefix, string name)
    {
        var database = prefix + Normalize(name);
        if (database.Length <= MaxDatabaseName)
        {
            return database;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(database)))[..16];
        return database[..(MaxDatabaseName - hash.Length - 1)] + "_" + hash;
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

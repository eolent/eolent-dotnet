using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace Eolent.Kernel.Load;

/// <summary>
/// Reads an old PostgreSQL database in one read-only, repeatable-read transaction: every entry of a run sees the same moment, and no statement can write. The connection string is never part of an exception
/// or a log, and neither is a message of the database, which can repeat values.
/// </summary>
public sealed class PostgreSqlLoadSource : ILoadSource
{
    /// <summary>The environment variable that holds the connection string.</summary>
    public const string EnvironmentVariable = "EOLENT_LOAD_SOURCE";

    private readonly string _connectionString;

    /// <summary>A source over <paramref name="connectionString"/>.</summary>
    public PostgreSqlLoadSource(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    /// <summary>The source that <see cref="EnvironmentVariable"/> names.</summary>
    public static PostgreSqlLoadSource FromEnvironment()
        => Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } text ? new(text) : throw new LoadRefusedException($"{EnvironmentVariable} holds no connection string.");

    /// <inheritdoc />
    public async Task<ILoadSnapshot> OpenAsync(CancellationToken cancellationToken)
    {
        NpgsqlConnection? connection = null;
        try
        {
            connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
            await using (var command = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
            {
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // The first query takes the snapshot, and its time is the time of the database.
            await using var now = new NpgsqlCommand("SELECT now()", connection, transaction);
            var readAt = (DateTime)(await now.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            return new Snapshot(connection, transaction, new DateTimeOffset(readAt, TimeSpan.Zero));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }

            throw Failed(exception);
        }
    }

    // No inner exception: its message can hold the server, the user or a value. Where it was thrown goes on without it.
    private static LoadFailedException Failed(Exception exception)
        => new("The old database could not be read (" + ((exception as DbException)?.SqlState ?? exception.GetType().Name) + ").") { Trace = LoadStopped.Trace(exception) };

    private sealed class Snapshot(NpgsqlConnection connection, NpgsqlTransaction transaction, DateTimeOffset readAt) : ILoadSnapshot
    {
        public DateTimeOffset ReadAt { get; } = readAt;

        public async Task<bool> CanWriteAsync(IReadOnlyList<string> tables, CancellationToken cancellationToken)
        {
            foreach (var table in tables)
            {
                try
                {
                    await using var command = new NpgsqlCommand("SELECT has_table_privilege(to_regclass(@table), 'INSERT, UPDATE, DELETE')", connection, transaction);
                    command.Parameters.AddWithValue("table", Table(table));
                    if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
                    {
                        return true;
                    }
                }
                catch (DbException exception)
                {
                    throw Failed(exception);
                }
            }

            return false;
        }

        public async IAsyncEnumerable<object?[]> ReadAsync(LoadRead read, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var from = read.Query is null ? Table(read.From) : "(\n" + read.Query + "\n)";
            if (read.Query is not null)
            {
                await CheckQueryAsync(from, read.IsSecret, cancellationToken).ConfigureAwait(false);
            }

            await using var command = new NpgsqlCommand(Sql(read, from), connection, transaction) { CommandTimeout = 0 };
            NpgsqlDataReader reader;
            try
            {
                reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbException exception)
            {
                throw Failed(exception);
            }

            await using (reader.ConfigureAwait(false))
            {
                while (true)
                {
                    object?[] row;
                    try
                    {
                        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            break;
                        }

                        row = new object?[reader.FieldCount];
                        for (var i = 0; i < row.Length; i++)
                        {
                            row[i] = Value(reader, i);
                        }
                    }
                    catch (DbException exception)
                    {
                        throw Failed(exception);
                    }

                    yield return row;
                }
            }
        }

        private static object? Value(NpgsqlDataReader reader, int ordinal)
        {
            try
            {
                return reader.IsDBNull(ordinal) ? null : reader.GetValue(ordinal);
            }
            catch (Exception exception) when (exception is InvalidCastException or OverflowException or ArgumentException)
            {
                // NaN, a number beyond decimal, a date beyond .NET, invalid bytes of a text, a type the driver does not know.
                return LoadBadValue.Instance;
            }
        }

        private async Task CheckQueryAsync(string from, Func<string, bool> isSecret, CancellationToken cancellationToken)
        {
            try
            {
                await using var command = new NpgsqlCommand("SELECT * FROM " + from + " AS f LIMIT 0", connection, transaction);
                await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SchemaOnly, cancellationToken).ConfigureAwait(false);
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    if (isSecret(reader.GetName(i)))
                    {
                        throw new LoadRefusedException($"The query of an entry has the secret column \"{reader.GetName(i)}\" in its result.");
                    }
                }
            }
            catch (DbException exception)
            {
                // A query that writes ends here: the transaction is read only (25006).
                throw Failed(exception);
            }
        }

        private static string Sql(LoadRead read, string from)
        {
            string Column(int? join, string name) => (join is { } i ? "j" + i.ToString(CultureInfo.InvariantCulture) : "f") + "." + Quote(name);
            var sql = new StringBuilder("SELECT ").AppendJoin(", ", read.Columns.Select(c => Column(c.Join, c.Name))).Append(" FROM ").Append(from).Append(" AS f");
            for (var i = 0; i < read.Joins.Count; i++)
            {
                var join = read.Joins[i];
                sql.Append(" LEFT JOIN ").Append(Table(join.Table)).Append(CultureInfo.InvariantCulture, $" AS j{i} ON ").Append(Column(i, join.Column)).Append(" = ").Append(Column(null, join.Of));
            }

            return read.KeyLength == 0 ? sql.ToString() : sql.Append(" ORDER BY ").AppendJoin(", ", read.Columns.Take(read.KeyLength).Select(c => Column(c.Join, c.Name))).ToString();
        }

        private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

        // schema.table, or a table of the search path.
        private static string Table(string name) => string.Join('.', name.Split('.').Select(Quote));

        public async ValueTask DisposeAsync()
        {
            // Nothing was written; the transaction ends with the connection.
            await transaction.DisposeAsync().ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Eolent.Kernel.Data;

/// <summary>One row of a record to lock: the class of its table and the value of that table's key.</summary>
public sealed record ImportedRow(Type EntityType, object Key);

/// <summary>
/// The locks of a change to a record that lives in the tables of another application (hub ADR 0018, decision 13). The other application writes without asking, so the version that the request names
/// is compared while the rows are locked: lock every row, the root first and the parts in a fixed order; read the record again and compare its version; then write; all in one transaction.
/// </summary>
public static class ImportedRows
{
    /// <summary>
    /// Locks <paramref name="rows"/> in their order until the transaction ends. A row that does not exist locks nothing on PostgreSQL (its root's lock holds back an insert that refers to it); SQL Server
    /// locks the range of the missing key. Call it inside a transaction.
    /// </summary>
    public static async Task LockAsync(this EolentDbContext context, IReadOnlyList<ImportedRow> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(rows);
        if (context.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Rows are locked until the transaction ends: begin one before LockAsync, or the locks are gone when it returns.");
        }

        var sql = context.GetService<ISqlGenerationHelper>();
        var sqlServer = context.Database.ProviderName?.Contains("SqlServer", StringComparison.Ordinal) == true;
        foreach (var row in rows)
        {
            var type = context.Model.FindEntityType(row.EntityType) ?? throw new ArgumentException($"{row.EntityType.Name} is not in the model.", nameof(rows));
            var table = type.GetTableName() ?? throw new ArgumentException($"{row.EntityType.Name} is not mapped to a table.", nameof(rows));
            var key = type.FindPrimaryKey() is { Properties.Count: 1 } primary ? primary.Properties[0] : throw new ArgumentException($"{row.EntityType.Name} has no key of one column.", nameof(rows));
            var column = sql.DelimitIdentifier(key.GetColumnName(StoreObjectIdentifier.Table(table, type.GetSchema()))!);
            var statement = "SELECT 1 FROM " + sql.DelimitIdentifier(table, type.GetSchema())
                + (sqlServer ? " WITH (UPDLOCK, HOLDLOCK, ROWLOCK) WHERE " + column + " = {0}" : " WHERE " + column + " = {0} FOR UPDATE");
            // The names come from the model and are delimited; the key is a parameter.
            await context.Database.ExecuteSqlRawAsync(statement, [row.Key], cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>The version of a record from the versions the database keeps for its rows (<c>xmin</c>, <c>rowversion</c> or a column of the table).</summary>
public static class RowVersions
{
    /// <summary>
    /// One opaque value for the rows of a record, root first and in the same order every time: it changes when any of them changes, and when a part appears or disappears (null is a row that is not there).
    /// </summary>
    public static string Combine(params object?[] versions)
    {
        ArgumentNullException.ThrowIfNull(versions);
        var text = new StringBuilder();
        foreach (var version in versions)
        {
            var value = version switch
            {
                null => null,
                byte[] bytes => Convert.ToHexString(bytes),
                DateTime time => time.ToString("O", CultureInfo.InvariantCulture),
                DateTimeOffset time => time.ToString("O", CultureInfo.InvariantCulture),
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                _ => version.ToString(),
            };
            // The length keeps two different lists of values from giving one text.
            text.Append(value is null ? "-" : value.Length.ToString(CultureInfo.InvariantCulture) + ":" + value).Append(';');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())).AsSpan(0, 16));
    }
}

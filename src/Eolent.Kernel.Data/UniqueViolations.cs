using System;
using System.Text.RegularExpressions;
using Eolent.Kernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data;

/// <summary>
/// Recognises the error of a unique index in the exception a provider raises, without referencing the providers: PostgreSQL <c>23505</c> (<c>PostgresException.SqlState</c>, with <c>ConstraintName</c>) and SQL Server
/// 2601 and 2627 (<c>SqlException.Number</c>, the name is in the message).
/// </summary>
internal static partial class UniqueViolations
{
    // The coupling to the provider packages is by name on purpose (no reference to either): a rename in a provider stops the mapping silently, and only the data contracts (UniqueViolationContract on PostgreSQL and SQL Server in CI) notice.
    /// <summary>The typed error when <paramref name="exception"/> or one of its causes is a unique violation; otherwise null.</summary>
    public static UniqueViolationException? Read(DbUpdateException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            var type = current.GetType();
            if (type.Name == "PostgresException" && type.GetProperty("SqlState")?.GetValue(current) is "23505")
            {
                return new UniqueViolationException("A unique index rejected the save.", exception) { ConstraintName = type.GetProperty("ConstraintName")?.GetValue(current) as string };
            }

            if (type.Name == "SqlException" && type.GetProperty("Number")?.GetValue(current) is int number && number is 2601 or 2627)
            {
                var match = Named().Match(current.Message);
                return new UniqueViolationException("A unique index rejected the save.", exception) { ConstraintName = match.Success ? match.Groups[1].Value : null };
            }
        }

        return null;
    }

    [GeneratedRegex("(?:index|constraint) '([^']+)'", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Named();
}

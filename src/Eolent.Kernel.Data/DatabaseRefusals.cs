using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Eolent.Kernel.Errors;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Eolent.Kernel.Data;

/// <summary>
/// Recognises the errors by which a rule of an existing database refuses a write (spec/error-format.md section 4b), without referencing the providers: PostgreSQL SQLSTATE class <c>23</c> (but not the unique
/// <c>23505</c>) and <c>P0001</c>; SQL Server 547, 515, 3609 and 50000 and higher. Only a write to the tables of bound-tenant entities, the imported ones, is such a refusal: elsewhere the same error is a fault.
/// </summary>
internal static partial class DatabaseRefusals
{
    /// <summary>Whether every entry is a row of an imported entity, of which there is at least one.</summary>
    public static bool Imported(IReadOnlyCollection<EntityEntry> entries)
        => entries.Count > 0 && entries.All(static e => e.Metadata.FindAnnotation(BoundTenantModelExtensions.Module) is not null);

    /// <summary>The typed error when <paramref name="exception"/> or one of its causes is such a refusal; otherwise null.</summary>
    public static DatabaseRefusedException? Read(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            var type = current.GetType();
            string? Text(string property) => type.GetProperty(property)?.GetValue(current) as string;
            if (type.Name == "PostgresException" && Text("SqlState") is { } state)
            {
                return state == "P0001" || (state.StartsWith("23", StringComparison.Ordinal) && state != "23505")
                    ? new DatabaseRefusedException(state, Text("TableName"), Text("ConstraintName"))
                    : null;
            }

            if (type.Name == "SqlException" && type.GetProperty("Number")?.GetValue(current) is int number)
            {
                if (number is not (547 or 515 or 3609) && number < 50000)
                {
                    return null;
                }

                // Only the server's own messages are read for names: the message of a trigger is the other application's text and may hold values.
                var names = number is 547 or 515;
                var table = names ? Table().Match(current.Message) : Match.Empty;
                var constraint = number == 547 ? Constraint().Match(current.Message) : Match.Empty;
                return new DatabaseRefusedException(number.ToString(CultureInfo.InvariantCulture), table.Success ? table.Groups[1].Value : null, constraint.Success ? constraint.Groups[1].Value : null);
            }
        }

        return null;
    }

    [GeneratedRegex("table [\"']([^\"']+)[\"']", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Table();

    [GeneratedRegex("constraint \"([^\"]+)\"", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Constraint();
}

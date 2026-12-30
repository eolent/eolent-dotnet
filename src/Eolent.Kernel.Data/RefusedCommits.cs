using System;

namespace Eolent.Kernel.Data;

/// <summary>
/// Recognises the errors of a commit that say for certain that nothing was committed: a lost serialization or a deadlock, a constraint that PostgreSQL checks at the commit (class 23) and an error raised by a trigger
/// (class P0). Any other failure, a lost connection above all, leaves it unknown, so what the transaction did outside the database must stay.
/// </summary>
internal static class RefusedCommits
{
    // By name on purpose, as in SerializationFailures.
    /// <summary>Whether <paramref name="exception"/> or one of its causes says that the commit did not happen.</summary>
    public static bool Is(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            var type = current.GetType();
            if (type.Name == "PostgresException" && type.GetProperty("SqlState")?.GetValue(current) is string state
                && (state is "40001" or "40P01" || state.StartsWith("23", StringComparison.Ordinal) || state.StartsWith("P0", StringComparison.Ordinal)))
            {
                return true;
            }

            if (type.Name == "SqlException" && type.GetProperty("Number")?.GetValue(current) is 1205 or 3960)
            {
                return true;
            }
        }

        return false;
    }
}

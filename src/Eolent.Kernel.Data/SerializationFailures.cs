using System;

namespace Eolent.Kernel.Data;

/// <summary>
/// Recognises the error of a transaction that lost against a concurrent one, in the exception a provider raises, without referencing the providers: PostgreSQL <c>40001</c> (<c>PostgresException.SqlState</c>,
/// serialization_failure) and SQL Server 3960 (<c>SqlException.Number</c>, an update conflict under snapshot isolation). A deadlock is not one of them: the providers' retrying strategies repeat it, and a caller
/// that sees it has a different problem.
/// </summary>
internal static class SerializationFailures
{
    // By name on purpose, as in UniqueViolations: the data contracts on PostgreSQL and SQL Server in CI notice a rename in a provider.
    /// <summary>Whether <paramref name="exception"/> or one of its causes is a serialization failure.</summary>
    public static bool Is(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            var type = current.GetType();
            if (type.Name == "PostgresException" && type.GetProperty("SqlState")?.GetValue(current) is "40001")
            {
                return true;
            }

            if (type.Name == "SqlException" && type.GetProperty("Number")?.GetValue(current) is 3960)
            {
                return true;
            }
        }

        return false;
    }
}

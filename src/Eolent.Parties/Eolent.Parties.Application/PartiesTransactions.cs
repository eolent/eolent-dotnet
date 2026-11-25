using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Persistence;

namespace Eolent.Parties.Application;

/// <summary>
/// Runs a use case of the module in a serialisable transaction (PRD X3) and turns a unique-index violation that still gets through into the validation error of the rule that the index backs (PRD X4).
/// Under the serialisable transaction a racing duplicate loses a conflict and the repeated attempt meets the check, which answers with the full message that names the existing record; the mapping is
/// the net for a provider whose retry is turned off.
/// </summary>
public static class PartiesTransactions
{
    /// <summary>Runs <paramref name="work"/> in a serialisable transaction of <paramref name="unit"/> and maps a unique violation that gets through to its validation error.</summary>
    public static async Task<T> RunAsync<T>(IUnitOfWork unit, Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(unit);
        // PostgreSQL reports a racing duplicate as a unique violation even in a serialisable transaction (the conflict is found when the index is touched, before the serialisation check): the work is run again,
        // and its own check now finds the winner and answers with the full message. A violation that survives the repeats is mapped to the message for a race.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await unit.ExecuteSerializableAsync(work, cancellationToken).ConfigureAwait(false);
            }
            catch (UniqueViolationException violation)
            {
                if (attempt >= Attempts)
                {
                    throw Map(violation);
                }
            }
        }
    }

    private const int Attempts = 3;

    // The index names are those EF gives (IX_<table>_<columns>); a name the database does not report, or an index with no message of its own, is the general "someone else changed the same data".
    /// <summary>The validation error of the rule that the unique index in <paramref name="violation"/> backs.</summary>
    public static EolentValidationException Map(UniqueViolationException violation)
    {
        var name = violation.ConstraintName ?? string.Empty;
        (string Code, string Path) = name switch
        {
            _ when name.Contains("RegistrationNumber", StringComparison.Ordinal) => ("Parties.Company.RegistrationNumberRaced", "registrationNumber"),
            _ when name.Contains("TaxNumber", StringComparison.Ordinal) => ("Parties.Company.TaxNumberRaced", "taxNumber"),
            _ when name.Contains("parties_company", StringComparison.Ordinal) && name.Contains("PersonId", StringComparison.Ordinal) => ("Parties.Company.PersonLinkRaced", "personId"),
            _ when name.Contains("parties_person", StringComparison.Ordinal) && name.Contains("Email", StringComparison.Ordinal) => ("Parties.Person.EmailRaced", "email"),
            _ when name.Contains("parties_relationship_name", StringComparison.Ordinal) && name.Contains("Code", StringComparison.Ordinal) => ("Parties.RelationshipName.CodeRaced", "code"),
            _ => ("Parties.Request.Conflict", string.Empty),
        };
        // The check that finds the existing record did not run, so the message is the one for a race (it has no place for the record): the same rule, the same field.
        return new EolentValidationException([new ValidationItem(Code, Path.Length == 0 ? null : Path)]);
    }
}

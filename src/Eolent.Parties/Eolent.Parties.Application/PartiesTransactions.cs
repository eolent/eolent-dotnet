using System;
using System.Collections.Generic;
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
internal static class PartiesTransactions
{
    public static async Task<T> RunAsync<T>(IUnitOfWork unit, Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(unit);
        try
        {
            return await unit.ExecuteSerializableAsync(work, cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException violation)
        {
            throw Map(violation);
        }
    }

    // The index names are those EF gives (IX_<table>_<columns>); a name the database does not report, or an index with no message of its own, is the general "someone else changed the same data".
    internal static EolentValidationException Map(UniqueViolationException violation)
    {
        var name = violation.ConstraintName ?? string.Empty;
        (string Code, string Path) = name switch
        {
            _ when name.Contains("RegistrationNumber", StringComparison.Ordinal) => ("Parties.Company.RegistrationNumberExists", "registrationNumber"),
            _ when name.Contains("TaxNumber", StringComparison.Ordinal) => ("Parties.Company.TaxNumberExists", "taxNumber"),
            _ when name.Contains("parties_company", StringComparison.Ordinal) && name.Contains("PersonId", StringComparison.Ordinal) => ("Parties.Company.PersonAlreadyLinked", "personId"),
            _ when name.Contains("parties_person", StringComparison.Ordinal) && name.Contains("Email", StringComparison.Ordinal) => ("Parties.Person.EmailExists", "email"),
            _ when name.Contains("parties_relationship_name", StringComparison.Ordinal) && name.Contains("Code", StringComparison.Ordinal) => ("Parties.RelationshipName.CodeExists", "code"),
            _ => ("Parties.Request.Conflict", string.Empty),
        };
        // The existing record is not known here (the check that finds it did not run): its place in the message stays empty.
        return new EolentValidationException([new ValidationItem(Code, Path.Length == 0 ? null : Path, null, new Dictionary<string, object?> { ["existingId"] = string.Empty })]);
    }
}

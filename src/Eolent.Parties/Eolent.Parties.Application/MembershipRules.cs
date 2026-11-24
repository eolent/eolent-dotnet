using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Eolent.Parties.Domain;
using FluentValidation;

namespace Eolent.Parties.Application;

/// <summary>What a client sends to link a person to a company (M1).</summary>
/// <param name="CompanyId">The company.</param>
/// <param name="PersonId">The person.</param>
/// <param name="RelationshipNameId">The relationship name, from the list.</param>
/// <param name="ValidFrom">The first day, required.</param>
/// <param name="Position">The position, free text.</param>
/// <param name="ValidTo">The last day, or null while it goes on.</param>
/// <param name="ReportsToMembershipId">The membership of the same company this one reports to.</param>
public sealed record CreateMembership(Guid? CompanyId, Guid? PersonId, Guid? RelationshipNameId, DateOnly? ValidFrom, string? Position = null, DateOnly? ValidTo = null, Guid? ReportsToMembershipId = null);

/// <summary>What a client sends to end a membership: the last day.</summary>
/// <param name="ValidTo">The last day of the membership.</param>
public sealed record EndMembership(DateOnly? ValidTo);

/// <summary>The rules of a membership request (M1).</summary>
public sealed class CreateMembershipValidator : AbstractValidator<CreateMembership>
{
    /// <summary>Creates the validator.</summary>
    public CreateMembershipValidator()
    {
        RuleFor(static m => m.CompanyId).NotNull();
        RuleFor(static m => m.PersonId).NotNull();
        RuleFor(static m => m.RelationshipNameId).NotNull();
        RuleFor(static m => m.ValidFrom).NotNull();
        RuleFor(static m => m.Position).MaximumLength(100);
        RuleFor(static m => m).Must(static m => m.ValidTo is null || m.ValidFrom is null || m.ValidTo >= m.ValidFrom).WithName("validTo").WithMessage("validTo is before validFrom");
        RuleFor(static m => m.ReportsToMembershipId).Must(static r => r != Guid.Empty);
    }
}

/// <summary>The fields of a membership that can be changed after it was created; the person, the company and the relationship name cannot (end the membership and create another).</summary>
public sealed class MembershipDraft
{
    /// <summary>The names a membership patch may carry.</summary>
    public static IReadOnlyList<string> PatchNames { get; } = ["position", "validFrom", "reportsToMembershipId"];

    /// <summary>The position.</summary>
    public string? Position { get; set; }

    /// <summary>The first day, as text.</summary>
    public string? ValidFrom { get; set; }

    /// <summary>The manager's membership, as text.</summary>
    public string? ReportsToMembershipId { get; set; }

    /// <summary>The draft of a stored membership with a patch applied.</summary>
    public static MembershipDraft From(Membership membership, MergePatch patch)
    {
        ArgumentNullException.ThrowIfNull(membership);
        ArgumentNullException.ThrowIfNull(patch);
        return new MembershipDraft
        {
            Position = patch.Apply("position", membership.Position),
            ValidFrom = patch.Apply("validFrom", membership.ValidFrom.ToString("O", CultureInfo.InvariantCulture)),
            ReportsToMembershipId = patch.Apply("reportsToMembershipId", membership.ReportsToMembershipId?.ToString()),
        };
    }

    /// <summary>The first day once it passed validation.</summary>
    public DateOnly ParsedValidFrom => DateOnly.ParseExact(ValidFrom!, "O", CultureInfo.InvariantCulture);

    /// <summary>The manager once it passed validation.</summary>
    public Guid? ParsedReportsTo => Guid.TryParse(ReportsToMembershipId, out var id) ? id : null;
}

/// <summary>The rules of a membership change.</summary>
public sealed class MembershipDraftValidator : AbstractValidator<MembershipDraft>
{
    /// <summary>Creates the validator.</summary>
    public MembershipDraftValidator()
    {
        RuleFor(static m => m.Position).MaximumLength(100);
        RuleFor(static m => m.ValidFrom).NotEmpty().Must(static v => DateOnly.TryParseExact(v, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)).WithMessage("validFrom is a date: yyyy-MM-dd");
        RuleFor(static m => m.ReportsToMembershipId).Must(static r => r is null || Guid.TryParse(r, out _)).WithMessage("reportsToMembershipId is not an identifier");
    }
}

/// <summary>What a client sends to add a relationship name (R1): a code and a display name per language.</summary>
/// <param name="Code">The code.</param>
/// <param name="Texts">The display names by language.</param>
public sealed record CreateRelationshipName(string? Code, IReadOnlyDictionary<string, string>? Texts);

/// <summary>The rules of a new relationship name.</summary>
public sealed partial class CreateRelationshipNameValidator : AbstractValidator<CreateRelationshipName>
{
    /// <summary>Creates the validator.</summary>
    public CreateRelationshipNameValidator()
    {
        RuleFor(static r => r.Code).NotEmpty().MaximumLength(50).Matches(CodePattern()).WithMessage("code is lower case letters, digits and single dashes");
        RuleFor(static r => r.Texts).NotNull().Must(static t => t is { Count: > 0 }).WithMessage("give a display name in at least one language");
        RuleForEach(static r => r.Texts).Must(static t => !string.IsNullOrWhiteSpace(t.Key) && t.Key.Length <= 10 && !string.IsNullOrWhiteSpace(t.Value) && t.Value.Length <= 100).WithMessage("a display name has a language (up to 10 characters) and a text (up to 100)");
        RuleFor(static r => r.Texts).Must(static t => t is null || t.Keys.Select(static k => k.Trim().ToLowerInvariant()).Distinct().Count() == t.Count).WithMessage("a language appears once, whatever its case");
    }

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex CodePattern();
}

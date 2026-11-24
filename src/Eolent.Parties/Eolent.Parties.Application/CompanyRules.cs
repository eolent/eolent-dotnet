using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Eolent.Parties.Domain;
using FluentValidation;

namespace Eolent.Parties.Application;

/// <summary>What a client sends to create a company (C1). Only the name and the kind are required.</summary>
/// <param name="Name">The name.</param>
/// <param name="Kind"><c>legalEntity</c> or <c>naturalPerson</c>.</param>
/// <param name="RegistrationNumber">The company registration number.</param>
/// <param name="TaxNumber">The tax (VAT) number.</param>
/// <param name="Country">The country, ISO 3166-1 alpha-2; required when a number is given.</param>
/// <param name="Email">The general e-mail address.</param>
/// <param name="Phone">The phone number.</param>
/// <param name="Language">The preferred language, a BCP 47 tag.</param>
/// <param name="Note">A free note.</param>
public sealed record CreateCompany(string? Name, string? Kind, string? RegistrationNumber = null, string? TaxNumber = null, string? Country = null, string? Email = null, string? Phone = null, string? Language = null, string? Note = null);

/// <summary>The properties of a company that a client can set, before and after a change: one shape for the rules of a creation and of a patch.</summary>
public sealed class CompanyDraft
{
    /// <summary>The names a company patch may carry.</summary>
    public static IReadOnlyList<string> PatchNames { get; } = ["name", "kind", "registrationNumber", "taxNumber", "country", "email", "phone", "language", "note", "personId"];

    /// <summary>The name.</summary>
    public string? Name { get; set; }

    /// <summary>The kind.</summary>
    public string? Kind { get; set; }

    /// <summary>The registration number as given.</summary>
    public string? RegistrationNumber { get; set; }

    /// <summary>The tax number as given.</summary>
    public string? TaxNumber { get; set; }

    /// <summary>The country as given.</summary>
    public string? Country { get; set; }

    /// <summary>The e-mail address as given.</summary>
    public string? Email { get; set; }

    /// <summary>The phone number as given.</summary>
    public string? Phone { get; set; }

    /// <summary>The language as given.</summary>
    public string? Language { get; set; }

    /// <summary>The note as given.</summary>
    public string? Note { get; set; }

    /// <summary>The person this company is the same human as (C4), as text: a UUID, or null for none.</summary>
    public string? PersonId { get; set; }

    /// <summary>The draft of a creation request.</summary>
    public static CompanyDraft From(CreateCompany request)
    {
        System.ArgumentNullException.ThrowIfNull(request);
        return new CompanyDraft { Name = request.Name, Kind = request.Kind, RegistrationNumber = request.RegistrationNumber, TaxNumber = request.TaxNumber, Country = request.Country, Email = request.Email, Phone = request.Phone, Language = request.Language, Note = request.Note };
    }

    /// <summary>The draft of a stored company with a patch applied.</summary>
    public static CompanyDraft From(Company company, MergePatch patch)
    {
        System.ArgumentNullException.ThrowIfNull(company);
        System.ArgumentNullException.ThrowIfNull(patch);
        return new CompanyDraft
        {
            Name = patch.Apply("name", company.Name),
            Kind = patch.Apply("kind", company.Kind),
            RegistrationNumber = patch.Apply("registrationNumber", company.RegistrationNumber),
            TaxNumber = patch.Apply("taxNumber", company.TaxNumber),
            Country = patch.Apply("country", company.Country),
            Email = patch.Apply("email", company.Email),
            Phone = patch.Apply("phone", company.Phone),
            Language = patch.Apply("language", company.Language),
            Note = patch.Apply("note", company.Note),
            PersonId = patch.Apply("personId", company.PersonId?.ToString()),
        };
    }

    /// <summary>Writes the normalised values into a company.</summary>
    public void ApplyTo(Company company)
    {
        System.ArgumentNullException.ThrowIfNull(company);
        company.Name = Name!.Trim();
        company.Kind = Kind!;
        company.RegistrationNumber = PartyText.Number(RegistrationNumber);
        company.TaxNumber = PartyText.Number(TaxNumber);
        company.Country = PartyText.Clean(Country)?.ToUpperInvariant();
        company.Email = PartyText.Email(Email);
        company.Phone = PartyText.Clean(Phone);
        company.Language = PartyText.Clean(Language);
        company.Note = PartyText.Clean(Note);
        company.PersonId = Guid.TryParse(PersonId, out var person) ? person : null;
    }
}

/// <summary>The rules of a company (C1, C3). They live here, in one place; the bridge turns a failure into the validation error of the error format.</summary>
public sealed partial class CompanyDraftValidator : AbstractValidator<CompanyDraft>
{
    /// <summary>The longest name.</summary>
    public const int NameLength = 255;

    /// <summary>Creates the validator.</summary>
    public CompanyDraftValidator()
    {
        RuleFor(static c => c.Name).NotEmpty().MaximumLength(NameLength);
        RuleFor(static c => c.Kind).NotEmpty().Must(static k => k is not null && CompanyKinds.All.Contains(k)).WithMessage("kind must be legalEntity or naturalPerson");
        RuleFor(static c => PartyText.Number(c.RegistrationNumber)).MaximumLength(50).WithName("registrationNumber");
        RuleFor(static c => PartyText.Number(c.TaxNumber)).MaximumLength(50).WithName("taxNumber");
        RuleFor(static c => c.Country).Must(static c => c is null || CountryCode().IsMatch(c.Trim())).WithMessage("country is an ISO 3166-1 alpha-2 code");
        RuleFor(static c => c.Country).NotEmpty().When(static c => PartyText.Number(c.RegistrationNumber) is not null || PartyText.Number(c.TaxNumber) is not null)
            .WithMessage("country is required when a registration or tax number is given");
        RuleFor(static c => c.Email).MaximumLength(320).Must(static e => e is null || e.Contains('@', System.StringComparison.Ordinal)).WithMessage("email is not an address");
        RuleFor(static c => c.Phone).MaximumLength(50);
        RuleFor(static c => c.Language).MaximumLength(10);
        RuleFor(static c => c.Note).MaximumLength(2000);
        RuleFor(static c => c.PersonId).Must(static p => p is null || Guid.TryParse(p, out _)).WithMessage("personId is not an identifier");
        RuleFor(static c => c).Must(static c => c.PersonId is null || c.Kind == CompanyKinds.NaturalPerson).WithName("personId")
            .WithMessage("only a company of kind naturalPerson is linked to a person");
    }

    [GeneratedRegex("^[A-Za-z]{2}$")]
    private static partial Regex CountryCode();
}

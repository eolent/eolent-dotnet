using System.Collections.Generic;
using Eolent.Parties.Domain;
using FluentValidation;

namespace Eolent.Parties.Application;

/// <summary>What a client sends to create a person (P1): the first and the last name are required.</summary>
/// <param name="FirstName">The first name.</param>
/// <param name="LastName">The last name.</param>
/// <param name="Title">A title.</param>
/// <param name="Email">The e-mail address, unique within the tenant.</param>
/// <param name="Phone">The phone number.</param>
/// <param name="Language">The preferred language.</param>
/// <param name="Note">A free note.</param>
/// <param name="ConfirmDistinct">True to confirm that a person with the same name is a different human (P3); needs the permission <c>Parties.People.ConfirmDistinct</c>.</param>
public sealed record CreatePerson(string? FirstName, string? LastName, string? Title = null, string? Email = null, string? Phone = null, string? Language = null, string? Note = null, bool ConfirmDistinct = false);

/// <summary>The properties of a person that a client can set, before and after a change.</summary>
public sealed class PersonDraft
{
    /// <summary>The names a person patch may carry.</summary>
    public static IReadOnlyList<string> PatchNames { get; } = ["firstName", "lastName", "title", "email", "phone", "language", "note", "confirmDistinct"];

    /// <summary>The names in a patch that are true or false.</summary>
    public static IReadOnlyList<string> PatchBooleans { get; } = ["confirmDistinct"];

    /// <summary>The first name.</summary>
    public string? FirstName { get; set; }

    /// <summary>The last name.</summary>
    public string? LastName { get; set; }

    /// <summary>The title.</summary>
    public string? Title { get; set; }

    /// <summary>The e-mail address as given.</summary>
    public string? Email { get; set; }

    /// <summary>The phone number.</summary>
    public string? Phone { get; set; }

    /// <summary>The language.</summary>
    public string? Language { get; set; }

    /// <summary>The note.</summary>
    public string? Note { get; set; }

    /// <summary>The draft of a creation request.</summary>
    public static PersonDraft From(CreatePerson request)
    {
        System.ArgumentNullException.ThrowIfNull(request);
        return new PersonDraft { FirstName = request.FirstName, LastName = request.LastName, Title = request.Title, Email = request.Email, Phone = request.Phone, Language = request.Language, Note = request.Note };
    }

    /// <summary>The draft of a stored person with a patch applied.</summary>
    public static PersonDraft From(Person person, MergePatch patch)
    {
        System.ArgumentNullException.ThrowIfNull(person);
        System.ArgumentNullException.ThrowIfNull(patch);
        return new PersonDraft
        {
            FirstName = patch.Apply("firstName", person.FirstName),
            LastName = patch.Apply("lastName", person.LastName),
            Title = patch.Apply("title", person.Title),
            Email = patch.Apply("email", person.Email),
            Phone = patch.Apply("phone", person.Phone),
            Language = patch.Apply("language", person.Language),
            Note = patch.Apply("note", person.Note),
        };
    }

    /// <summary>Writes the normalised values into a person, and the key of the name.</summary>
    public void ApplyTo(Person person)
    {
        System.ArgumentNullException.ThrowIfNull(person);
        person.FirstName = FirstName!.Trim();
        person.LastName = LastName!.Trim();
        person.Title = PartyText.Clean(Title);
        person.Email = PartyText.Email(Email);
        person.Phone = PartyText.Clean(Phone);
        person.Language = PartyText.Clean(Language);
        person.Note = PartyText.Clean(Note);
        person.NameKey = PartyText.NameKey(person.FirstName, person.LastName);
    }
}

/// <summary>The rules of a person (P1).</summary>
public sealed class PersonDraftValidator : AbstractValidator<PersonDraft>
{
    /// <summary>Creates the validator.</summary>
    public PersonDraftValidator()
    {
        RuleFor(static p => p.FirstName).NotEmpty().MaximumLength(100);
        RuleFor(static p => p.LastName).NotEmpty().MaximumLength(100);
        RuleFor(static p => p.Title).MaximumLength(50);
        RuleFor(static p => p.Email).MaximumLength(320).Must(static e => e is null || e.Contains('@', System.StringComparison.Ordinal)).WithMessage("email is not an address");
        RuleFor(static p => p.Phone).MaximumLength(50);
        RuleFor(static p => p.Language).MaximumLength(10);
        RuleFor(static p => p.Note).MaximumLength(2000);
        RuleFor(static p => PartyText.NameKey(p.FirstName, p.LastName)).MaximumLength(200).WithName("name");
    }
}

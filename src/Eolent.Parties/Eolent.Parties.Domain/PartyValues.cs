using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Eolent.Parties.Domain;

/// <summary>The kinds of company (C1).</summary>
public static class CompanyKinds
{
    /// <summary>An organisation with its own registration.</summary>
    public const string LegalEntity = "legalEntity";

    /// <summary>A real person who acts as a legal entity: a sole trader, or a private customer who is invoiced.</summary>
    public const string NaturalPerson = "naturalPerson";

    /// <summary>All kinds.</summary>
    public static IReadOnlyList<string> All { get; } = [LegalEntity, NaturalPerson];
}

/// <summary>The states of a company or a person (PRD section 5). Erasure is a state of its own: <c>ErasedAt</c> is set and the status is <see cref="Deactivated"/>.</summary>
public static class PartyStatuses
{
    /// <summary>In use.</summary>
    public const string Active = "active";

    /// <summary>Kept and resolvable by id, but not chosen for a new reference (D1).</summary>
    public const string Deactivated = "deactivated";
}

/// <summary>The types of address (C2).</summary>
public static class AddressTypes
{
    /// <summary>The registered office.</summary>
    public const string RegisteredOffice = "registeredOffice";

    /// <summary>A postal address.</summary>
    public const string Postal = "postal";

    /// <summary>A delivery address.</summary>
    public const string Delivery = "delivery";

    /// <summary>Anything else.</summary>
    public const string Other = "other";

    /// <summary>All types.</summary>
    public static IReadOnlyList<string> All { get; } = [RegisteredOffice, Postal, Delivery, Other];
}

/// <summary>How the module normalises text for comparison and storage (ERD section 2: the application computes the keys, so no rule depends on the collation of a database).</summary>
public static class PartyText
{
    /// <summary>A registration or tax number as it is stored and compared: letters and digits only, upper case. Null for text with none.</summary>
    public static string? Number(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var kept = new string([.. value.Where(char.IsLetterOrDigit).Select(static c => char.ToUpperInvariant(c))]);
        return kept.Length == 0 ? null : kept;
    }

    /// <summary>An e-mail address as it is stored and compared: trimmed and lower case. Null when empty.</summary>
    public static string? Email(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

    /// <summary>Text with the empty string turned into null and the ends trimmed.</summary>
    public static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// A comparison key for a human name: lower case, accents removed, whitespace collapsed (P3, M2a). The words are sorted, so "Jan Nowak" and "Nowak Jan" have the same key.
    /// </summary>
    public static string NameKey(string? firstName, string? lastName)
    {
        var words = Plain((firstName ?? string.Empty) + " " + (lastName ?? string.Empty)).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', words.Order(StringComparer.Ordinal));
    }

    /// <summary>The text in lower case with its accents removed: what a name search compares.</summary>
    public static string Plain(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var decomposed = text.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(char.ToLowerInvariant(c));
            }
        }

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }
}

/// <summary>The relationship names every tenant starts with (PRD R2).</summary>
public static class StartingRelationshipNames
{
    /// <summary>The codes and their English display names.</summary>
    public static IReadOnlyList<(string Code, string English)> All { get; } =
    [
        ("owner", "Owner"),
        ("director", "Director"),
        ("employee", "Employee"),
        ("contact", "Contact"),
        ("accountant", "Accountant"),
    ];
}


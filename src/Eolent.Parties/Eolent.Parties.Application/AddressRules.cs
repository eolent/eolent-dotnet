using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Eolent.Parties.Domain;
using FluentValidation;

namespace Eolent.Parties.Application;

/// <summary>What a client sends to add an address to a company (C2).</summary>
/// <param name="Type">The type: <c>registeredOffice</c>, <c>postal</c>, <c>delivery</c> or <c>other</c>.</param>
/// <param name="Line1">The first line.</param>
/// <param name="Line2">The second line.</param>
/// <param name="City">The city.</param>
/// <param name="PostalCode">The postal code.</param>
/// <param name="Region">The region.</param>
/// <param name="Country">The country, ISO 3166-1 alpha-2.</param>
/// <param name="IsPrimary">Whether this address becomes the primary one. The first address of a company is primary whatever is sent.</param>
public sealed record CreateAddress(string? Type, string? Line1, string? Line2, string? City, string? PostalCode, string? Region, string? Country, bool IsPrimary = false);

/// <summary>The properties of an address that a client can set, before and after a change.</summary>
public sealed class AddressDraft
{
    /// <summary>The names an address patch may carry.</summary>
    public static IReadOnlyList<string> PatchNames { get; } = ["type", "line1", "line2", "city", "postalCode", "region", "country", "isPrimary"];

    /// <summary>The names in a patch that are true or false.</summary>
    public static IReadOnlyList<string> PatchBooleans { get; } = ["isPrimary"];

    /// <summary>The type.</summary>
    public string? Type { get; set; }

    /// <summary>The first line.</summary>
    public string? Line1 { get; set; }

    /// <summary>The second line.</summary>
    public string? Line2 { get; set; }

    /// <summary>The city.</summary>
    public string? City { get; set; }

    /// <summary>The postal code.</summary>
    public string? PostalCode { get; set; }

    /// <summary>The region.</summary>
    public string? Region { get; set; }

    /// <summary>The country.</summary>
    public string? Country { get; set; }

    /// <summary>The draft of a creation request.</summary>
    public static AddressDraft From(CreateAddress request)
    {
        System.ArgumentNullException.ThrowIfNull(request);
        return new AddressDraft { Type = request.Type, Line1 = request.Line1, Line2 = request.Line2, City = request.City, PostalCode = request.PostalCode, Region = request.Region, Country = request.Country };
    }

    /// <summary>The draft of a stored address with a patch applied.</summary>
    public static AddressDraft From(CompanyAddress address, MergePatch patch)
    {
        System.ArgumentNullException.ThrowIfNull(address);
        System.ArgumentNullException.ThrowIfNull(patch);
        return new AddressDraft
        {
            Type = patch.Apply("type", address.Type),
            Line1 = patch.Apply("line1", address.Line1),
            Line2 = patch.Apply("line2", address.Line2),
            City = patch.Apply("city", address.City),
            PostalCode = patch.Apply("postalCode", address.PostalCode),
            Region = patch.Apply("region", address.Region),
            Country = patch.Apply("country", address.Country),
        };
    }

    /// <summary>Writes the normalised values into an address.</summary>
    public void ApplyTo(CompanyAddress address)
    {
        System.ArgumentNullException.ThrowIfNull(address);
        address.Type = Type!;
        address.Line1 = Line1!.Trim();
        address.Line2 = PartyText.Clean(Line2);
        address.City = City!.Trim();
        address.PostalCode = PartyText.Clean(PostalCode);
        address.Region = PartyText.Clean(Region);
        address.Country = Country!.Trim().ToUpperInvariant();
    }
}

/// <summary>The rules of an address (C2).</summary>
public sealed partial class AddressDraftValidator : AbstractValidator<AddressDraft>
{
    /// <summary>Creates the validator.</summary>
    public AddressDraftValidator()
    {
        RuleFor(static a => a.Type).NotEmpty().Must(static t => t is not null && AddressTypes.All.Contains(t)).WithMessage("type is not one of the address types");
        RuleFor(static a => a.Line1).NotEmpty().MaximumLength(255);
        RuleFor(static a => a.Line2).MaximumLength(255);
        RuleFor(static a => a.City).NotEmpty().MaximumLength(100);
        RuleFor(static a => a.PostalCode).MaximumLength(20);
        RuleFor(static a => a.Region).MaximumLength(100);
        RuleFor(static a => a.Country).NotEmpty().Must(static c => c is not null && CountryCode().IsMatch(c.Trim())).WithMessage("country is an ISO 3166-1 alpha-2 code");
    }

    [GeneratedRegex("^[A-Za-z]{2}$")]
    private static partial Regex CountryCode();
}

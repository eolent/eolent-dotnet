using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Localization;
using Eolent.Kernel.Settings;

namespace Eolent.Kernel.Translations;

/// <summary>The languages in which a tenant keeps the texts of its records: the setting <c>Localization.ContentLanguages</c> (spec/content-languages.md section 2).</summary>
public static class ContentLanguages
{
    /// <summary>The name of the setting; the module <c>localization</c> declares it.</summary>
    public const string SettingName = "Localization.ContentLanguages";

    /// <summary>The largest number of tags.</summary>
    public const int MaxLanguages = 20;

    /// <summary>The tags of <paramref name="value"/>, the main language first; null when a tag is not well formed, is there twice (compared without case) or there are more than <see cref="MaxLanguages"/>.</summary>
    public static IReadOnlyList<string>? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tags = new List<string>();
        foreach (var part in value.Split(','))
        {
            var tag = part.Trim();
            if (!CultureNegotiator.IsValidTag(tag) || !seen.Add(tag) || tags.Count >= MaxLanguages)
            {
                return null;
            }

            tags.Add(tag);
        }

        return tags;
    }

    /// <summary>The languages of the current tenant: the first is the main one, the others are offered for translations. Empty when the tenant has none.</summary>
    public static async Task<IReadOnlyList<string>> GetAsync(ISettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return Parse(await settings.GetAsync<string>(SettingName, null, cancellationToken).ConfigureAwait(false)) ?? [];
    }

    /// <summary>Refuses a value of the setting that <see cref="Parse"/> does not accept.</summary>
    /// <exception cref="EolentValidationException"><c>400 Eolent.Validation</c>.</exception>
    public static void Require(string? value)
    {
        if (Parse(value) is null)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Invalid", "/value")]);
        }
    }
}

using System.Collections.Generic;

namespace Eolent.Localization.Contracts;

/// <summary>The body of <c>GET /api/v1/localization/resources/{culture}</c> (spec/localization.md section 6).</summary>
/// <param name="Culture">The culture the requested value resolved to; it is also the <c>Content-Language</c>.</param>
/// <param name="Messages">Every message key of every installed module and the platform, with its text for <paramref name="Culture"/>, the culture fallback already applied (the tenant step excepted).</param>
public sealed record LocalizationResources(string Culture, IReadOnlyDictionary<string, string> Messages);

/// <summary>The languages in which the tenant keeps the texts of its records, the main one first (spec/content-languages.md section 2).</summary>
/// <param name="Languages">BCP 47 tags; empty when the setting is empty.</param>
public sealed record ContentLanguagesResponse(IReadOnlyList<string> Languages);

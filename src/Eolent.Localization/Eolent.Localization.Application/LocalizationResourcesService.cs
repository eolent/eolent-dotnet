using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Localization;
using Eolent.Localization.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eolent.Localization.Application;

/// <summary>The messages for a culture and a hash of their content, which the HTTP layer turns into an <c>ETag</c>.</summary>
/// <param name="Resources">The response body.</param>
/// <param name="ContentHash">A hash of the culture and every key and text; equal for equal content, whatever installed it.</param>
public sealed record LocalizationResourcesResult(LocalizationResources Resources, string ContentHash);

/// <summary>Resolves a culture and returns the messages of every installed module for it (spec/localization.md section 6).</summary>
public interface ILocalizationResourcesService
{
    /// <summary>
    /// The messages for <paramref name="culture"/>: the culture resolves to a file of that culture, else of its parent tags, else the deployment's default culture. The tenant is
    /// not used, and <c>Accept-Language</c> is not read: the caller names the culture.
    /// </summary>
    /// <exception cref="EolentValidationException"><c>400 Eolent.Validation</c> with an invalid item for the parameter <c>culture</c>: the value is not a BCP 47 tag.</exception>
    Task<LocalizationResourcesResult> GetAsync(string culture, CancellationToken cancellationToken);
}

/// <summary>Holds computed responses for the process. The catalog never changes after startup, so an entry is valid as long as the deployment default is the same.</summary>
public sealed class LocalizationResourcesCache
{
    // The keys are a culture the catalog has files for and the deployment default, so the number of entries is small; the cap only guards against a pathological setting history.
    private const int MaxEntries = 256;

    private readonly ConcurrentDictionary<(string Culture, string DeploymentDefault), LocalizationResourcesResult> _entries = new();

    internal LocalizationResourcesResult GetOrAdd(string culture, string deploymentDefault, Func<LocalizationResourcesResult> create)
    {
        if (_entries.Count >= MaxEntries)
        {
            _entries.Clear();
        }

        return _entries.GetOrAdd((culture, deploymentDefault), static (_, factory) => factory(), create);
    }
}

internal sealed class LocalizationResourcesService : ILocalizationResourcesService
{
    private readonly IMessageLocalizer _localizer;
    private readonly IDefaultCultureProvider _defaults;
    private readonly LocalizationResourcesCache _cache;

    public LocalizationResourcesService(IMessageLocalizer localizer, IDefaultCultureProvider defaults, LocalizationResourcesCache cache)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(defaults);
        ArgumentNullException.ThrowIfNull(cache);
        _localizer = localizer;
        _defaults = defaults;
        _cache = cache;
    }

    public async Task<LocalizationResourcesResult> GetAsync(string culture, CancellationToken cancellationToken)
    {
        if (!CultureNegotiator.IsValidTag(culture))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("culture")]);
        }

        var deploymentDefault = await _defaults.GetDeploymentDefaultAsync(cancellationToken).ConfigureAwait(false);

        // A culture the platform has no file for is served from the deployment default (and says so in its culture field), as in section 5 step 2 and 4. A deployment default that has no file
        // either is not claimed: the messages then come from en, and so does the culture field.
        var resolved = _localizer.ChooseCulture(culture) ?? _localizer.ChooseCulture(deploymentDefault) ?? "en";
        return _cache.GetOrAdd(resolved, deploymentDefault, () =>
        {
            var resources = new LocalizationResources(resolved, _localizer.All(resolved, deploymentDefault));
            return new LocalizationResourcesResult(resources, Hash(resources));
        });
    }

    private static string Hash(LocalizationResources resources)
    {
        var text = new StringBuilder(resources.Culture).Append('\n');
        foreach (var (key, value) in resources.Messages.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            // Length-prefixed, so no key or text can be made to look like another pair.
            text.Append(key.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(key).Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..32];
    }
}

/// <summary>Registers the use cases of the localization module.</summary>
public static class LocalizationApplicationExtensions
{
    /// <summary>Adds <see cref="ILocalizationResourcesService"/> and its cache.</summary>
    public static IServiceCollection AddLocalizationApplication(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<LocalizationResourcesCache>();
        services.TryAddScoped<ILocalizationResourcesService, LocalizationResourcesService>();
        return services;
    }
}

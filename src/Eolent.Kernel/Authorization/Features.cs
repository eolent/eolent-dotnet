using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;

namespace Eolent.Kernel.Authorization;

/// <summary>Where the per-tenant values of features are stored. Set by a host principal or by the commercial layer; the settings and features module (D16) implements it.</summary>
public interface IFeatureOverrideStore
{
    /// <summary>The overrides a tenant has, by feature name. A feature without an override is absent.</summary>
    Task<IReadOnlyDictionary<string, JsonElement>> GetOverridesAsync(Guid tenantId, CancellationToken cancellationToken);
}

/// <summary>An in-memory <see cref="IFeatureOverrideStore"/> for tests, samples and development.</summary>
public sealed class InMemoryFeatureOverrideStore : IFeatureOverrideStore
{
    private readonly ConcurrentDictionary<Guid, Dictionary<string, JsonElement>> _overrides = new();

    /// <summary>Sets the override of a feature for a tenant; the value is a JSON boolean, number or string.</summary>
    public void Set(Guid tenantId, string feature, object value)
    {
        var element = JsonSerializer.SerializeToElement(value);
        _overrides.AddOrUpdate(tenantId, _ => new Dictionary<string, JsonElement> { [feature] = element }, (_, existing) => new Dictionary<string, JsonElement>(existing) { [feature] = element });
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, JsonElement>> GetOverridesAsync(Guid tenantId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyDictionary<string, JsonElement>>(_overrides.GetValueOrDefault(tenantId) ?? new Dictionary<string, JsonElement>());
}

/// <summary>Reads the effective value of features for a tenant (spec/permissions.md section 3).</summary>
public interface IFeatureChecker
{
    /// <summary>
    /// The effective value: the tenant's override if one is set and has the feature's type, otherwise the manifest default, otherwise <c>false</c>,
    /// <c>0</c> or the empty string. The result is a <see cref="bool"/>, a <see cref="long"/> or a <see cref="string"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The feature is not declared by any installed module.</exception>
    Task<object> GetValueAsync(Guid tenantId, string feature, CancellationToken cancellationToken);

    /// <summary>Whether a boolean feature is on for the tenant.</summary>
    /// <exception cref="InvalidOperationException">The feature is not declared or is not boolean.</exception>
    Task<bool> IsEnabledAsync(Guid tenantId, string feature, CancellationToken cancellationToken);

    /// <summary>Throws <c>403 Eolent.FeatureDisabled</c> when a boolean feature is off for the tenant.</summary>
    Task RequireEnabledAsync(Guid tenantId, string feature, CancellationToken cancellationToken);

    /// <summary>The effective value of every declared feature, by feature name.</summary>
    Task<IReadOnlyDictionary<string, object>> GetAllAsync(Guid tenantId, CancellationToken cancellationToken);
}

internal sealed class FeatureChecker : IFeatureChecker
{
    private readonly IPermissionCatalog _catalog;
    private readonly IFeatureOverrideStore _overrides;

    public FeatureChecker(IPermissionCatalog catalog, IFeatureOverrideStore overrides)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(overrides);
        _catalog = catalog;
        _overrides = overrides;
    }

    public async Task<object> GetValueAsync(Guid tenantId, string feature, CancellationToken cancellationToken)
    {
        var info = Find(feature);
        var overrides = await _overrides.GetOverridesAsync(tenantId, cancellationToken).ConfigureAwait(false);
        return Value(info, overrides);
    }

    public async Task<bool> IsEnabledAsync(Guid tenantId, string feature, CancellationToken cancellationToken)
    {
        var info = Find(feature);
        if (info.ValueType != ManifestValueType.Boolean)
        {
            throw new InvalidOperationException($"The feature \"{feature}\" is not boolean, so it cannot gate an operation (spec/permissions.md section 3).");
        }

        return (bool)await GetValueAsync(tenantId, feature, cancellationToken).ConfigureAwait(false);
    }

    public async Task RequireEnabledAsync(Guid tenantId, string feature, CancellationToken cancellationToken)
    {
        if (!await IsEnabledAsync(tenantId, feature, cancellationToken).ConfigureAwait(false))
        {
            throw new EolentException("Eolent.FeatureDisabled", 403);
        }
    }

    public async Task<IReadOnlyDictionary<string, object>> GetAllAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var overrides = await _overrides.GetOverridesAsync(tenantId, cancellationToken).ConfigureAwait(false);
        var result = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (var feature in _catalog.Features)
        {
            result[feature.Name] = Value(feature, overrides);
        }

        return result;
    }

    private FeatureInfo Find(string feature)
        => _catalog.FindFeature(feature) ?? throw new InvalidOperationException($"The feature \"{feature}\" is not declared by any installed module.");

    private static object Value(FeatureInfo info, IReadOnlyDictionary<string, JsonElement> overrides)
    {
        if (overrides.TryGetValue(info.Name, out var set) && Convert(info.ValueType, set) is { } overridden)
        {
            return overridden;
        }

        // An override of the wrong type is ignored, so a bad value can never turn a feature on by accident.
        if (info.Default is { } declared && Convert(info.ValueType, declared) is { } fromManifest)
        {
            return fromManifest;
        }

        return info.ValueType switch
        {
            ManifestValueType.Boolean => false,
            ManifestValueType.WholeNumber => 0L,
            _ => string.Empty,
        };
    }

    private static object? Convert(ManifestValueType type, JsonElement element) => type switch
    {
        ManifestValueType.Boolean when element.ValueKind is JsonValueKind.True or JsonValueKind.False => element.GetBoolean(),
        ManifestValueType.WholeNumber when element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var number) => number,
        ManifestValueType.Text when element.ValueKind == JsonValueKind.String => element.GetString() ?? string.Empty,
        _ => null,
    };
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Settings.Application;

/// <summary>A setting as the operations of spec/settings.md section 3 show it, at one level.</summary>
/// <param name="Name">The declared name.</param>
/// <param name="ValueType">The manifest's value type: <c>boolean</c>, <c>integer</c>, <c>number</c>, <c>string</c> or <c>secret</c>.</param>
/// <param name="Scope">The manifest's scope: <c>global</c>, <c>tenant</c> or <c>user</c>.</param>
/// <param name="Value">The value that applies at the level (the level's own, else the next level, else the default); null for a secret, which is never shown.</param>
/// <param name="IsSet">Whether a value is set at exactly this level.</param>
/// <param name="UpdatedAt">For a secret that is set, when it was last changed; null otherwise.</param>
public sealed record SettingView(string Name, string ValueType, string Scope, JsonElement? Value, bool IsSet, DateTimeOffset? UpdatedAt);

/// <summary>
/// The use cases of the settings module: list, read, set and clear the values of declared settings at the tenant level (the current tenant) or at the global level (spec/settings.md section 3).
/// Values go through <see cref="ISettings"/>, so a secret is encrypted before it is stored and never read back here.
/// </summary>
public sealed class SettingsAdministration
{
    private readonly ISettings _settings;
    private readonly IModuleCatalog _modules;
    private readonly ITenantContext _tenant;
    private readonly IConflictRetry? _retry;

    /// <summary>Creates the use cases.</summary>
    public SettingsAdministration(ISettings settings, IModuleCatalog modules, ITenantContext tenant, IConflictRetry? retry = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(modules);
        ArgumentNullException.ThrowIfNull(tenant);
        _settings = settings;
        _modules = modules;
        _tenant = tenant;
        _retry = retry;
    }

    /// <summary>
    /// The settings that can be set at the level, in name order: on the host (<paramref name="host"/> true) every declared setting, in a tenant the ones whose scope is <c>tenant</c> or
    /// <c>user</c>.
    /// </summary>
    public async Task<IReadOnlyList<SettingView>> ListAsync(bool host, CancellationToken cancellationToken)
    {
        var views = new List<SettingView>();
        foreach (var setting in Declared(host).OrderBy(static s => s.Name, StringComparer.Ordinal))
        {
            views.Add(await ViewAsync(setting, host, cancellationToken).ConfigureAwait(false));
        }

        return views;
    }

    /// <summary>One setting at the level.</summary>
    /// <exception cref="EolentException"><c>404 Eolent.NotFound</c>: no installed module declares it, or it cannot be set at the level.</exception>
    public Task<SettingView> GetAsync(string name, bool host, CancellationToken cancellationToken)
        => ViewAsync(Find(name, host), host, cancellationToken);

    /// <summary>Sets the level's value and returns the setting as it is now.</summary>
    /// <exception cref="EolentException"><c>404 Eolent.NotFound</c> as for <see cref="GetAsync"/>.</exception>
    /// <exception cref="EolentValidationException"><c>400 Eolent.Validation</c>: the value does not have the setting's type, or a secret is empty.</exception>
    public async Task<SettingView> SetAsync(string name, bool host, JsonElement? value, CancellationToken cancellationToken)
    {
        var setting = Find(name, host);
        if (value is not { } given || given.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Required", "/value")]);
        }

        await _settings.SetAsync(setting.Name, Level(host), given, Context(host), cancellationToken).ConfigureAwait(false);
        return await ViewAsync(setting, host, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes the level's value, so the next level applies; nothing happens when none is set.</summary>
    /// <exception cref="EolentException"><c>404 Eolent.NotFound</c> as for <see cref="GetAsync"/>.</exception>
    public async Task ClearAsync(string name, bool host, CancellationToken cancellationToken)
    {
        var setting = Find(name, host);
        var level = Level(host);
        var context = Context(host);
        if (_retry is null)
        {
            await _settings.RemoveAsync(setting.Name, level, context, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Of two clears at once one finds the row gone when it saves. It has no precondition to fail, so it is run again and finds nothing to clear.
        await _retry.RunAsync((services, token) => services.GetRequiredService<ISettings>().RemoveAsync(setting.Name, level, context, token), cancellationToken).ConfigureAwait(false);
    }

    private IEnumerable<ManifestSetting> Declared(bool host)
        => _modules.Manifests.SelectMany(static m => m.Settings).Where(s => host || s.Scope != SettingScope.Global);

    private ManifestSetting Find(string name, bool host)
        => Declared(host).FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal)) ?? throw EolentException.NotFound();

    private static SettingLevel Level(bool host) => host ? SettingLevel.Global : SettingLevel.Tenant;

    private SettingContext Context(bool host) => host ? SettingContext.Global : new SettingContext(_tenant.RequireTenantId());

    private async Task<SettingView> ViewAsync(ManifestSetting setting, bool host, CancellationToken cancellationToken)
    {
        var level = Level(host);
        var context = Context(host);
        var state = await _settings.GetStateAsync(setting.Name, level, context, cancellationToken).ConfigureAwait(false);
        if (setting.ValueType == ManifestValueType.Secret)
        {
            return new SettingView(setting.Name, "secret", ScopeName(setting.Scope), null, state.IsSet, state.IsSet ? state.UpdatedAt : null);
        }

        JsonElement value = setting.ValueType switch
        {
            ManifestValueType.Boolean => JsonSerializer.SerializeToElement(await _settings.GetAsync<bool>(setting.Name, context, cancellationToken).ConfigureAwait(false)),
            ManifestValueType.WholeNumber => JsonSerializer.SerializeToElement(await _settings.GetAsync<long>(setting.Name, context, cancellationToken).ConfigureAwait(false)),
            ManifestValueType.Number => JsonSerializer.SerializeToElement(await _settings.GetAsync<double>(setting.Name, context, cancellationToken).ConfigureAwait(false)),
            _ => JsonSerializer.SerializeToElement(await _settings.GetAsync<string>(setting.Name, context, cancellationToken).ConfigureAwait(false)),
        };
        return new SettingView(setting.Name, TypeName(setting.ValueType), ScopeName(setting.Scope), value, state.IsSet, null);
    }

    private static string TypeName(ManifestValueType type) => type switch
    {
        ManifestValueType.Boolean => "boolean",
        ManifestValueType.WholeNumber => "integer",
        ManifestValueType.Number => "number",
        ManifestValueType.Secret => "secret",
        _ => "string",
    };

    private static string ScopeName(SettingScope scope) => scope switch
    {
        SettingScope.Tenant => "tenant",
        SettingScope.User => "user",
        _ => "global",
    };
}

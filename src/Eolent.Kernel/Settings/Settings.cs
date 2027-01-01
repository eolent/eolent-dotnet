using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Localization;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.Kernel.Settings;

/// <summary>The level a setting value is stored at.</summary>
public enum SettingLevel
{
    /// <summary>One value for the deployment.</summary>
    Global,

    /// <summary>A value of one tenant, overriding the global one.</summary>
    Tenant,

    /// <summary>A value of one user in a tenant, overriding the tenant and global ones.</summary>
    User,
}

/// <summary>Who a setting is read or written for.</summary>
/// <param name="TenantId">The tenant, or null for the deployment level.</param>
/// <param name="UserId">The user, or null for the tenant or deployment level.</param>
public sealed record SettingContext(Guid? TenantId = null, Guid? UserId = null)
{
    /// <summary>The deployment itself: no tenant, no user.</summary>
    public static SettingContext Global { get; } = new();
}

/// <summary>A value stored at one level, with the time it was last changed.</summary>
/// <param name="Value">The stored value: for a secret setting the protected text, never the plain value.</param>
/// <param name="UpdatedAt">When the value was last set, or null when the store does not keep the time.</param>
public sealed record SettingEntry(JsonElement Value, DateTimeOffset? UpdatedAt);

/// <summary>Whether a value is set at one level, and when it was last changed: what the API shows of a secret setting (spec/settings.md section 2).</summary>
/// <param name="IsSet">A value is set at exactly this level.</param>
/// <param name="UpdatedAt">When it was last set; null when it is not set or the store does not keep the time.</param>
public sealed record SettingState(bool IsSet, DateTimeOffset? UpdatedAt);

/// <summary>
/// Where setting values are stored. The settings module implements it over a database. A store never sees the plain value of a secret setting: <see cref="ISettings"/> protects it
/// with the <see cref="ISecretProtector"/> before it is stored.
/// </summary>
public interface ISettingStore
{
    /// <summary>The value stored at exactly this level, or null when none is set.</summary>
    Task<JsonElement?> GetAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, CancellationToken cancellationToken);

    /// <summary>The value stored at exactly this level with the time of its last change, or null when none is set. A store that does not keep the time keeps this default.</summary>
    async Task<SettingEntry?> GetEntryAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, CancellationToken cancellationToken)
        => await GetAsync(name, level, tenantId, userId, cancellationToken).ConfigureAwait(false) is { } value ? new SettingEntry(value, null) : null;

    /// <summary>Stores a value at this level, replacing the earlier one.</summary>
    Task SetAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, JsonElement value, CancellationToken cancellationToken);

    /// <summary>Removes the value at this level, so the next level (or the default) applies again.</summary>
    Task RemoveAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, CancellationToken cancellationToken);
}

/// <summary>An in-memory <see cref="ISettingStore"/> for tests, samples and development.</summary>
public sealed class InMemorySettingStore : ISettingStore
{
    private readonly ConcurrentDictionary<(string Name, SettingLevel Level, Guid? Tenant, Guid? User), SettingEntry> _values = new();
    private readonly TimeProvider _time;

    /// <summary>Creates an empty store that stamps changes with <paramref name="time"/> (the system clock when null).</summary>
    public InMemorySettingStore(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <inheritdoc />
    public Task<JsonElement?> GetAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, CancellationToken cancellationToken)
        => Task.FromResult(_values.TryGetValue((name, level, tenantId, userId), out var entry) ? (JsonElement?)entry.Value : null);

    /// <inheritdoc />
    public Task<SettingEntry?> GetEntryAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, CancellationToken cancellationToken)
        => Task.FromResult(_values.TryGetValue((name, level, tenantId, userId), out var entry) ? entry : null);

    /// <inheritdoc />
    public Task SetAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, JsonElement value, CancellationToken cancellationToken)
    {
        _values[(name, level, tenantId, userId)] = new SettingEntry(value.Clone(), _time.GetUtcNow());
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RemoveAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, CancellationToken cancellationToken)
    {
        _values.TryRemove((name, level, tenantId, userId), out _);
        return Task.CompletedTask;
    }
}

/// <summary>Settings of the settings system.</summary>
public sealed class SettingsOptions
{
    /// <summary>How long a value read from the store is cached in the process. A write through <see cref="ISettings"/> drops the entry at once; a write by another instance reaches this one within this time.</summary>
    public TimeSpan CacheDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// After a store read fails (or is cancelled by a time limit), reads that are not cached fail at once for this long instead of calling the store again, so an outage of the
    /// store does not add its latency to every request, error responses included. Zero turns it off.
    /// </summary>
    public TimeSpan FailureBackoff { get; set; } = TimeSpan.FromSeconds(5);
}

/// <summary>Reads and writes the settings that modules declare in their manifests.</summary>
public interface ISettings
{
    /// <summary>
    /// The effective value for <paramref name="context"/> (the current tenant and user when null): the most specific level that the setting's declared scope allows and
    /// that has a value (user, then tenant, then global), otherwise the manifest default, otherwise <c>false</c>, <c>0</c> or the empty string. <typeparamref name="T"/> is
    /// <see cref="bool"/>, <see cref="long"/> or <see cref="int"/>, <see cref="double"/> or <see cref="string"/>, matching the setting's value type.
    /// </summary>
    /// <exception cref="InvalidOperationException">The setting is not declared by any installed module, or <typeparamref name="T"/> does not match its value type.</exception>
    Task<T> GetAsync<T>(string name, SettingContext? context = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// The value stored at exactly <paramref name="level"/> for <paramref name="context"/>, or null when the level has none (no fallback, no default): what a settings page
    /// shows as "overridden here".
    /// </summary>
    Task<T?> GetAtLevelAsync<T>(string name, SettingLevel level, SettingContext? context = null, CancellationToken cancellationToken = default)
        where T : struct;

    /// <summary>The string stored at exactly <paramref name="level"/>, or null.</summary>
    Task<string?> GetStringAtLevelAsync(string name, SettingLevel level, SettingContext? context = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores a value. The level must be one the setting's scope allows (a <c>global</c> setting only at the global level, a <c>tenant</c> setting at global and tenant level), a
    /// tenant or user level needs the tenant (and user) in <paramref name="context"/>, and the value must have the setting's type.
    /// </summary>
    /// <exception cref="EolentValidationException"><c>400 Eolent.Validation</c>: the level or the value is not acceptable.</exception>
    Task SetAsync(string name, SettingLevel level, object value, SettingContext? context = null, CancellationToken cancellationToken = default);

    /// <summary>Removes the value at a level, so the next level or the default applies again.</summary>
    Task RemoveAsync(string name, SettingLevel level, SettingContext? context = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether a value is set at exactly <paramref name="level"/> for <paramref name="context"/>, and when it was last changed: for a secret setting this is all the API shows (spec/settings.md
    /// section 2). A secret that cannot be decrypted (its key is gone) is not set. It reads the store, not the cache.
    /// </summary>
    Task<SettingState> GetStateAsync(string name, SettingLevel level, SettingContext? context = null, CancellationToken cancellationToken = default);
}

/// <summary>The cache of values read from the store, shared by all requests of the process. Registered by <c>AddEolentSettings</c>.</summary>
public sealed class SettingCache
{
    private long _generation;
    private long _failedUntilTicks;

    internal bool IsBackingOff(DateTimeOffset now) => now.UtcTicks < Interlocked.Read(ref _failedUntilTicks);

    internal void BackOff(DateTimeOffset until) => Interlocked.Exchange(ref _failedUntilTicks, until.UtcTicks);

    private long _nextSweepTicks;

    internal ConcurrentDictionary<(string Name, SettingLevel Level, Guid? Tenant, Guid? User), (DateTimeOffset Expires, JsonElement? Value)> Entries { get; } = new();

    /// <summary>How many values are cached.</summary>
    public int Count => Entries.Count;

    /// <summary>Changes with every invalidation, so a read that started before a write can tell its value may be stale and does not cache it.</summary>
    internal long Generation => Interlocked.Read(ref _generation);

    internal void Invalidate((string Name, SettingLevel Level, Guid? Tenant, Guid? User) key)
    {
        Interlocked.Increment(ref _generation);
        Entries.TryRemove(key, out _);
    }

    /// <summary>Drops expired entries, at most once per <paramref name="interval"/>, so entries of tenants and users that stopped asking do not pile up.</summary>
    internal void SweepIfDue(DateTimeOffset now, TimeSpan interval)
    {
        var due = Interlocked.Read(ref _nextSweepTicks);
        if (now.UtcTicks < due || Interlocked.CompareExchange(ref _nextSweepTicks, now.UtcTicks + Math.Max(interval.Ticks, TimeSpan.TicksPerSecond), due) != due)
        {
            return;
        }

        foreach (var entry in Entries)
        {
            if (entry.Value.Expires <= now)
            {
                Entries.TryRemove(entry);
            }
        }
    }
}

internal sealed partial class SettingsService : ISettings
{
    private readonly IModuleCatalog _modules;
    private readonly ISettingStore _store;
    private readonly SettingCache _cache;
    private readonly SettingsOptions _options;
    private readonly TimeProvider _time;
    private readonly ITenantContext? _tenant;
    private readonly ICallerAccessor? _caller;
    private readonly ISecretProtector? _protector;
    private readonly ILogger<SettingsService> _logger;

    public SettingsService(
        IModuleCatalog modules,
        ISettingStore store,
        SettingCache cache,
        SettingsOptions options,
        TimeProvider time,
        ITenantContext? tenant = null,
        ICallerAccessor? caller = null,
        ISecretProtector? protector = null,
        ILogger<SettingsService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(modules);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _modules = modules;
        _store = store;
        _cache = cache;
        _options = options;
        _time = time;
        _tenant = tenant;
        _caller = caller;
        _protector = protector;
        _logger = logger ?? NullLogger<SettingsService>.Instance;
    }

    public async Task<T> GetAsync<T>(string name, SettingContext? context = null, CancellationToken cancellationToken = default)
    {
        var setting = Find(name);
        CheckType(setting, typeof(T));
        var who = Resolve(context);
        foreach (var level in LevelsFor(setting.Scope))
        {
            if (!HasOwner(level, who))
            {
                continue;
            }

            var value = await ReadAsync(name, level, who, cancellationToken).ConfigureAwait(false);
            if (value is { } found && Reveal(setting, Convert(setting.ValueType, found)) is { } typed && Fit(typed, typeof(T)) is { } fitted)
            {
                return (T)fitted;
            }
        }

        // An invalid stored value is ignored, so a bad value can never break a read: the default applies.
        var fallback = setting.Default is { } declared && Convert(setting.ValueType, declared) is { } fromManifest ? fromManifest : TypeDefault(setting.ValueType);
        return (T)(Fit(fallback, typeof(T)) ?? Fit(TypeDefault(setting.ValueType), typeof(T))!);
    }

    public async Task<T?> GetAtLevelAsync<T>(string name, SettingLevel level, SettingContext? context = null, CancellationToken cancellationToken = default)
        where T : struct
    {
        var setting = Find(name);
        CheckType(setting, typeof(T));
        var who = Resolve(context);
        if (!LevelsFor(setting.Scope).Contains(level) || !HasOwner(level, who))
        {
            return null;
        }

        var value = await ReadAsync(name, level, who, cancellationToken).ConfigureAwait(false);
        return value is { } found && Convert(setting.ValueType, found) is { } typed && Fit(typed, typeof(T)) is { } fitted ? (T)fitted : null;
    }

    public async Task<string?> GetStringAtLevelAsync(string name, SettingLevel level, SettingContext? context = null, CancellationToken cancellationToken = default)
    {
        var setting = Find(name);
        CheckType(setting, typeof(string));
        var who = Resolve(context);
        if (!LevelsFor(setting.Scope).Contains(level) || !HasOwner(level, who))
        {
            return null;
        }

        var value = await ReadAsync(name, level, who, cancellationToken).ConfigureAwait(false);
        return value is { } found ? Reveal(setting, Convert(setting.ValueType, found)) as string : null;
    }

    public async Task SetAsync(string name, SettingLevel level, object value, SettingContext? context = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        var setting = Find(name);
        var who = Resolve(context);
        CheckLevel(setting, level, who);
        var element = JsonSerializer.SerializeToElement(value);
        if (Convert(setting.ValueType, element) is null)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Invalid", "/value")]);
        }

        // spec/content-languages.md section 2: a list with a tag that is not well formed, or with a tag twice, is refused.
        if (name == Translations.ContentLanguages.SettingName)
        {
            Translations.ContentLanguages.Require(element.GetString());
        }

        if (setting.ValueType == ManifestValueType.Secret)
        {
            // spec/settings.md section 2: an empty secret is refused; the store only ever sees the protected text.
            if (element.GetString() is not { Length: > 0 } plain)
            {
                throw new EolentValidationException([new ValidationItem("Eolent.Validation.Required", "/value")]);
            }

            element = JsonSerializer.SerializeToElement(Protector(setting).Protect(SecretPurposes.Setting(name), plain));
        }

        await _store.SetAsync(name, level, Owner(level, who).Tenant, Owner(level, who).User, element, cancellationToken).ConfigureAwait(false);
        _cache.Invalidate((name, level, Owner(level, who).Tenant, Owner(level, who).User));
    }

    public async Task RemoveAsync(string name, SettingLevel level, SettingContext? context = null, CancellationToken cancellationToken = default)
    {
        var setting = Find(name);
        var who = Resolve(context);
        CheckLevel(setting, level, who);
        await _store.RemoveAsync(name, level, Owner(level, who).Tenant, Owner(level, who).User, cancellationToken).ConfigureAwait(false);
        _cache.Invalidate((name, level, Owner(level, who).Tenant, Owner(level, who).User));
    }

    public async Task<SettingState> GetStateAsync(string name, SettingLevel level, SettingContext? context = null, CancellationToken cancellationToken = default)
    {
        var setting = Find(name);
        var who = Resolve(context);
        if (!LevelsFor(setting.Scope).Contains(level) || !HasOwner(level, who))
        {
            return new SettingState(false, null);
        }

        var (tenant, user) = Owner(level, who);
        var entry = await _store.GetEntryAsync(name, level, tenant, user, cancellationToken).ConfigureAwait(false);

        // A secret counts as set only when it can be read: one whose key is gone shows as not set, so the operator sees that it must be set again (the log says so too).
        return entry is { } found && Reveal(setting, Convert(setting.ValueType, found.Value)) is not null ? new SettingState(true, found.UpdatedAt) : new SettingState(false, null);
    }

    private ISecretProtector Protector(ManifestSetting setting)
        => _protector ?? throw new InvalidOperationException(
            $"The setting \"{setting.Name}\" is a secret, and no ISecretProtector is registered: call AddEolentDataProtection in the host (Eolent.Kernel.AspNetCore).");

    // The plain value of a secret, or the value itself for any other setting. A secret that cannot be decrypted (its key is gone, or the stored text is damaged) is treated like any
    // other bad stored value: the next level or the default applies, and the log names the setting (never the value) so an operator can set it again.
    private object? Reveal(ManifestSetting setting, object? stored)
    {
        if (setting.ValueType != ManifestValueType.Secret || stored is not string text)
        {
            return stored;
        }

        if (Protector(setting).TryUnprotect(SecretPurposes.Setting(setting.Name), text, out var plain, out _))
        {
            return plain;
        }

        LogUnreadableSecret(_logger, setting.Name);
        return null;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The stored value of the secret setting {SettingName} cannot be decrypted (its key is not in the key ring, or the value is damaged); set it again")]
    private static partial void LogUnreadableSecret(ILogger logger, string settingName);

    private ManifestSetting Find(string name)
        => _modules.Manifests.SelectMany(static m => m.Settings).FirstOrDefault(s => s.Name == name)
            ?? throw new InvalidOperationException($"The setting \"{name}\" is not declared by any installed module.");

    private SettingContext Resolve(SettingContext? context)
    {
        if (context is not null)
        {
            return context;
        }

        // Without an explicit context: the tenant of the request and, for a person, the user of the request.
        var user = _caller?.Current is { Kind: PrincipalKind.User } caller ? caller.Id : (Guid?)null;
        return new SettingContext(_tenant?.CurrentTenantId, user);
    }

    private static IEnumerable<SettingLevel> LevelsFor(SettingScope scope) => scope switch
    {
        SettingScope.User => [SettingLevel.User, SettingLevel.Tenant, SettingLevel.Global],
        SettingScope.Tenant => [SettingLevel.Tenant, SettingLevel.Global],
        _ => [SettingLevel.Global],
    };

    private static bool HasOwner(SettingLevel level, SettingContext who) => level switch
    {
        SettingLevel.User => who.TenantId is not null && who.UserId is not null,
        SettingLevel.Tenant => who.TenantId is not null,
        _ => true,
    };

    private static (Guid? Tenant, Guid? User) Owner(SettingLevel level, SettingContext who) => level switch
    {
        SettingLevel.User => (who.TenantId, who.UserId),
        SettingLevel.Tenant => (who.TenantId, null),
        _ => (null, null),
    };

    private static void CheckLevel(ManifestSetting setting, SettingLevel level, SettingContext who)
    {
        if (!LevelsFor(setting.Scope).Contains(level))
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.UnknownValue", "/level")]);
        }

        if (!HasOwner(level, who))
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Required", level == SettingLevel.User && who.TenantId is not null ? "/userId" : "/tenantId")]);
        }
    }

    private async Task<JsonElement?> ReadAsync(string name, SettingLevel level, SettingContext who, CancellationToken cancellationToken)
    {
        var (tenant, user) = Owner(level, who);
        var key = (name, level, tenant, user);
        var now = _time.GetUtcNow();
        if (_cache.Entries.TryGetValue(key, out var cached) && cached.Expires > now)
        {
            return cached.Value;
        }

        if (_cache.IsBackingOff(now))
        {
            throw new InvalidOperationException("The settings store failed a moment ago; it is not asked again until the back-off has passed.");
        }

        var generation = _cache.Generation;
        JsonElement? value;
        try
        {
            value = await _store.GetAsync(name, level, tenant, user, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (_options.FailureBackoff > TimeSpan.Zero && BackOffNow(now))
        {
            throw;
        }

        // A write that finished while the store was being read may have made this value stale: serve it once, do not keep it.
        if (_cache.Generation == generation)
        {
            _cache.Entries[key] = (now + _options.CacheDuration, value);
            if (_cache.Generation != generation)
            {
                // A write landed while the entry was being stored: drop it so the next read goes to the store.
                _cache.Entries.TryRemove(key, out _);
            }

            _cache.SweepIfDue(now, _options.CacheDuration);
        }

        return value;
    }

    // Used in an exception filter: records the failure and returns false so the exception is not caught here.
    private bool BackOffNow(DateTimeOffset now)
    {
        _cache.BackOff(now + _options.FailureBackoff);
        return false;
    }

    private static void CheckType(ManifestSetting setting, Type requested)
    {
        var ok = setting.ValueType switch
        {
            ManifestValueType.Boolean => requested == typeof(bool),
            ManifestValueType.WholeNumber => requested == typeof(long) || requested == typeof(int),
            ManifestValueType.Number => requested == typeof(double),
            _ => requested == typeof(string),
        };
        if (!ok)
        {
            throw new InvalidOperationException($"The setting \"{setting.Name}\" has the value type {setting.ValueType}, which cannot be read as {requested.Name}.");
        }
    }

    // A stored whole number outside the int range cannot be read as int: null, so the next level or the default applies like for any other bad value.
    private static object? Fit(object value, Type requested)
        => requested == typeof(int) ? value is long whole && whole is >= int.MinValue and <= int.MaxValue ? (int)whole : null : value;

    private static object? Convert(ManifestValueType type, JsonElement element) => type switch
    {
        ManifestValueType.Boolean when element.ValueKind is JsonValueKind.True or JsonValueKind.False => element.GetBoolean(),
        ManifestValueType.WholeNumber when element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var whole) => whole,
        ManifestValueType.Number when element.ValueKind == JsonValueKind.Number => element.GetDouble(),
        ManifestValueType.Text or ManifestValueType.Secret when element.ValueKind == JsonValueKind.String => element.GetString() ?? string.Empty,
        _ => null,
    };

    private static object TypeDefault(ManifestValueType type) => type switch
    {
        ManifestValueType.Boolean => false,
        ManifestValueType.WholeNumber => 0L,
        ManifestValueType.Number => 0.0,
        _ => string.Empty,
    };
}

/// <summary>
/// The default cultures of spec/localization.md section 5, from the setting <c>Localization.DefaultCulture</c> (declared by the platform module
/// <c>localization</c>): the tenant's own value is step 3, the global value step 4. Where no installed module declares the setting, there is no tenant default and the deployment default is <c>en</c>.
/// </summary>
public sealed class SettingsDefaultCultureProvider : IDefaultCultureProvider
{
    /// <summary>The setting, declared by the localization module.</summary>
    public const string SettingName = "Localization.DefaultCulture";

    private readonly ISettings _settings;
    private readonly IModuleCatalog _modules;

    /// <summary>Creates the provider.</summary>
    public SettingsDefaultCultureProvider(ISettings settings, IModuleCatalog modules)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(modules);
        _settings = settings;
        _modules = modules;
    }

    /// <inheritdoc />
    public async Task<string> GetDeploymentDefaultAsync(CancellationToken cancellationToken)
    {
        if (!Declared())
        {
            return "en";
        }

        var value = await _settings.GetStringAtLevelAsync(SettingName, SettingLevel.Global, SettingContext.Global, cancellationToken).ConfigureAwait(false);
        return Valid(value) ?? "en";
    }

    /// <inheritdoc />
    public async Task<string?> GetTenantDefaultAsync(Guid? tenantId, CancellationToken cancellationToken)
    {
        if (tenantId is null || !Declared())
        {
            return null;
        }

        return Valid(await _settings.GetStringAtLevelAsync(SettingName, SettingLevel.Tenant, new SettingContext(tenantId), cancellationToken).ConfigureAwait(false));
    }

    private bool Declared() => _modules.Manifests.Any(static m => m.Settings.Any(static s => s.Name == SettingName));

    // A culture that is not a well-formed tag is ignored, so a bad value can never break error responses.
    private static string? Valid(string? tag) => CultureNegotiator.IsValidTag(tag) ? tag : null;
}

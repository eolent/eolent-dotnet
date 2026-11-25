using System;
using System.Collections.Concurrent;
using System.Linq;

namespace Eolent.Identity.Application;

/// <summary>
/// Remembers, per instance and for <see cref="IdentityOptions.PrincipalCacheDuration"/>, which principal a token's tenant, issuer and subject belong to and whether it may sign in, so a request does not read the
/// database to find its caller. A change made by this instance (disabling a user) drops the entry at once; another instance keeps it until it expires, which is the bound on locking out a disabled user.
/// </summary>
public sealed class PrincipalCache : IPrincipalCache
{
    /// <summary>The most entries kept; past it the expired ones are swept and, when that is not enough, the cache is emptied.</summary>
    public const int MaxEntries = 10_000;

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly IdentityOptions _options;
    private readonly TimeProvider _time;

    private sealed record Entry(Guid PrincipalId, bool MaySignIn, DateTimeOffset ExpiresAt);

    /// <summary>Creates the cache.</summary>
    public PrincipalCache(IdentityOptions options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _options = options;
        _time = time;
    }

    /// <summary>How many entries are cached (a probe for tests and diagnostics).</summary>
    public int Count => _entries.Count;

    /// <summary>The cache key of a token.</summary>
    public static string Key(Guid tenantId, string issuer, string subject) => string.Concat(tenantId.ToString("N"), "|", issuer, "|", subject);

    /// <summary>What is remembered for the key: the principal and whether it may sign in, or null.</summary>
    public (Guid PrincipalId, bool MaySignIn)? TryGet(string key)
        => _entries.TryGetValue(key, out var entry) && entry.ExpiresAt > _time.GetUtcNow() ? (entry.PrincipalId, entry.MaySignIn) : null;

    /// <summary>Remembers the principal for the key.</summary>
    public void Set(string key, Guid principalId, bool maySignIn)
    {
        if (_options.PrincipalCacheDuration <= TimeSpan.Zero)
        {
            return;
        }

        var now = _time.GetUtcNow();
        if (_entries.Count >= MaxEntries)
        {
            foreach (var pair in _entries.Where(p => p.Value.ExpiresAt <= now))
            {
                _entries.TryRemove(pair.Key, out _);
            }

            if (_entries.Count >= MaxEntries)
            {
                _entries.Clear();
            }
        }

        _entries[key] = new Entry(principalId, maySignIn, now + _options.PrincipalCacheDuration);
    }

    /// <inheritdoc />
    public void Invalidate(Guid principalId)
    {
        foreach (var pair in _entries.Where(p => p.Value.PrincipalId == principalId))
        {
            _entries.TryRemove(pair.Key, out _);
        }
    }
}

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Tenants;
using Eolent.Tenants.Application;
using Eolent.Tenants.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Tenants.Infrastructure;

/// <summary>
/// Tells tenant resolution which tenants exist, from the tenants table, through a short cache. A change made by this process drops the entries of the tenant at once (the old and the new slug included) and
/// bumps a generation, so a read that began before the change cannot put its stale result back. Another instance sees a change within <see cref="TenantsOptions.DirectoryCacheDuration"/>, which is why a slug
/// that a rename gave up is held for a cooldown. Unknown tenants are cached for a short time too, so a flood of requests naming an unknown slug does not reach the database each time. A duration of zero caches
/// nothing. A failure of the store is not cached and reaches the caller, so resolution fails closed.
/// </summary>
public sealed class TenantDirectory : ITenantDirectory, ITenantCacheInvalidator
{
    /// <summary>How long an unknown tenant is remembered.</summary>
    public static readonly TimeSpan MissDuration = TimeSpan.FromSeconds(2);

    /// <summary>The most entries kept: past it the expired ones are swept, and when they are not enough the cache is emptied, so a stream of distinct unknown slugs cannot grow it without bound.</summary>
    public const int MaxEntries = 10_000;

    private readonly IServiceScopeFactory _scopes;
    private readonly TenantsOptions _options;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private long _generation;

    private sealed record Entry(TenantInfo? Tenant, DateTimeOffset ExpiresAt);

    /// <summary>Creates the directory; it lives as long as the application.</summary>
    public TenantDirectory(IServiceScopeFactory scopes, TenantsOptions options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _scopes = scopes;
        _options = options;
        _time = time;
    }

    /// <inheritdoc />
    public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken)
        => FindAsync("id:" + id.ToString("D"), async (store, token) => await store.GetAsync(id, token).ConfigureAwait(false), cancellationToken);

    /// <inheritdoc />
    public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(slug);
        return FindAsync("slug:" + slug, async (store, token) => await store.FindBySlugAsync(slug, token).ConfigureAwait(false), cancellationToken);
    }

    /// <inheritdoc />
    public void Invalidate(Guid tenantId, params string[] slugs)
    {
        ArgumentNullException.ThrowIfNull(slugs);
        Interlocked.Increment(ref _generation);
        _entries.TryRemove("id:" + tenantId.ToString("D"), out _);
        foreach (var slug in slugs)
        {
            _entries.TryRemove("slug:" + slug, out _);
        }
    }

    private async Task<TenantInfo?> FindAsync(string key, Func<ITenantStore, CancellationToken, Task<Tenant?>> load, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (_entries.TryGetValue(key, out var cached) && cached.ExpiresAt > now)
        {
            return cached.Tenant;
        }

        var generation = Interlocked.Read(ref _generation);
        TenantInfo? found;
        await using (var scope = _scopes.CreateAsyncScope())
        {
            var tenant = await load(scope.ServiceProvider.GetRequiredService<ITenantStore>(), cancellationToken).ConfigureAwait(false);
            found = tenant is null ? null : new TenantInfo(tenant.Id, tenant.Slug, tenant.Status, tenant.Name);
        }

        // A change that committed while this read was running bumped the generation: the result may be stale and is not kept.
        if (_options.DirectoryCacheDuration > TimeSpan.Zero && Interlocked.Read(ref _generation) == generation)
        {
            var expires = now + (found is null ? MissDuration : _options.DirectoryCacheDuration);
            if (_entries.Count >= MaxEntries)
            {
                Sweep(now);
            }

            _entries[key] = new Entry(found, expires);
            if (found is not null)
            {
                // Both ways to find a tenant are filled by one read.
                _entries["id:" + found.Id.ToString("D")] = new Entry(found, expires);
                _entries["slug:" + found.Slug] = new Entry(found, expires);
            }
        }

        return found;
    }

    // Drops the entries that have expired; when that is not enough (every entry is fresh) everything goes, which only costs a read each. Entries are never evicted otherwise.
    private void Sweep(DateTimeOffset now)
    {
        foreach (var pair in _entries)
        {
            if (pair.Value.ExpiresAt <= now)
            {
                _entries.TryRemove(pair.Key, out _);
            }
        }

        if (_entries.Count >= MaxEntries)
        {
            _entries.Clear();
        }
    }

    /// <summary>How many entries are cached (a probe for tests and diagnostics).</summary>
    public int Count => _entries.Count;
}

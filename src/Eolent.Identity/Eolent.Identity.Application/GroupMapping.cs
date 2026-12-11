using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Domain;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Tenants;

namespace Eolent.Identity.Application;

/// <summary>
/// Records what tokens carried and what the external source answered, for the report of the mapping (hub <c>spec/permissions.md</c> section 2, Checking the mapping). Recording never delays a request: an
/// implementation writes in the background, at most once per name per five minutes, so a count is a lower bound.
/// </summary>
public interface IGroupMappingRecorder
{
    /// <summary>A token passed with these groups; <c>null</c> is a token without the groups claim.</summary>
    void RecordToken(IReadOnlyList<string>? groups);

    /// <summary>The source answered the check of a mapping row of <paramref name="scope"/> (<c>tenant</c> or <c>host</c>).</summary>
    void RecordExternal(string scope, ExternalCheck check, bool allowed);
}

/// <summary>One change to a <see cref="GroupSighting"/>: add <see cref="Tokens"/> to its count and, when <see cref="Seen"/>, set its last-seen time.</summary>
/// <param name="Kind">A <see cref="GroupSightingKinds"/> value.</param>
/// <param name="Name">The name.</param>
/// <param name="Tokens">How many to add.</param>
/// <param name="Seen">Whether the time of the sighting is the new last-seen time.</param>
public sealed record SightingUpdate(string Kind, string Name, long Tokens, bool Seen);

/// <summary>Reads and writes the sightings. Host-level: no tenant.</summary>
public interface IGroupSightingStore
{
    /// <summary>Applies the updates at <paramref name="now"/>, in one save. Returns false when a parallel writer of the same row won (nothing was saved; the caller repeats the call in a new scope).</summary>
    Task<bool> UpsertAsync(IReadOnlyList<SightingUpdate> updates, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Every sighting, not tracked.</summary>
    Task<IReadOnlyList<GroupSighting>> ListAsync(CancellationToken cancellationToken);

    /// <summary>The time recording began; it is written by the first call.</summary>
    Task<DateTimeOffset> EnsureSinceAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Drops the rows nobody touched since <paramref name="cutoff"/> (not the <see cref="GroupSightingKinds.Since"/> row).</summary>
    Task<int> PruneAsync(DateTimeOffset cutoff, CancellationToken cancellationToken);
}

/// <summary>One mapping row in the report.</summary>
/// <param name="Group">The group name.</param>
/// <param name="Role">The role name, or <see cref="GroupRoleOptions.Administrator"/>.</param>
/// <param name="Scope"><c>tenant</c> or <c>host</c>.</param>
/// <param name="Holders">How many users or operators hold the role from a mapping now.</param>
/// <param name="TenantsWithoutRole">Tenant rows only: how many active tenants have no role of that name.</param>
/// <param name="LastSeenAt">When a token last carried the group in the window, or null.</param>
public sealed record GroupMappingRow(string Group, string Role, string Scope, int Holders, int? TenantsWithoutRole, DateTimeOffset? LastSeenAt);

/// <summary>A group that tokens carried and no row maps.</summary>
/// <param name="Name">The name.</param>
/// <param name="Tokens">A lower bound of the tokens that carried it.</param>
/// <param name="LastSeenAt">When one last did.</param>
public sealed record UnmappedGroup(string Name, long Tokens, DateTimeOffset LastSeenAt);

/// <summary>Tokens without the groups claim.</summary>
/// <param name="Claim">The claim name looked for.</param>
/// <param name="Count">A lower bound of them.</param>
/// <param name="LastSeenAt">When one last came, or null.</param>
public sealed record TokensWithoutGroups(string Claim, long Count, DateTimeOffset? LastSeenAt);

/// <summary>One row of the external source's mapping in the report.</summary>
/// <param name="Resource">The resource the permission service is asked about.</param>
/// <param name="Verb">The verb.</param>
/// <param name="Scope"><c>tenant</c> or <c>host</c>.</param>
/// <param name="Grants">The Eolent permissions the row grants.</param>
/// <param name="Answers">A lower bound of the answers about it in the window.</param>
/// <param name="LastAllowedAt">When the source last allowed it in the window, or null.</param>
public sealed record ExternalGrantRowReport(string Resource, string Verb, string Scope, IReadOnlyList<string> Grants, long Answers, DateTimeOffset? LastAllowedAt);

/// <summary>The report of the mapping: what tokens carried over the last 90 days (it never says what exists at the company).</summary>
/// <param name="Since">When recording began.</param>
/// <param name="Rows">One per mapping row.</param>
/// <param name="UnmappedGroups">The groups no row maps, the most recent first, at most 200.</param>
/// <param name="UnmappedTruncated">Whether older names were dropped.</param>
/// <param name="TokensWithoutGroups">The count of tokens without the groups claim.</param>
/// <param name="ExternalGrants">One per row of the external source's mapping; null where grants do not come from outside.</param>
public sealed record GroupMappingReport(
    DateTimeOffset Since,
    IReadOnlyList<GroupMappingRow> Rows,
    IReadOnlyList<UnmappedGroup> UnmappedGroups,
    bool UnmappedTruncated,
    TokensWithoutGroups TokensWithoutGroups,
    IReadOnlyList<ExternalGrantRowReport>? ExternalGrants)
{
    /// <summary>The window every count and time covers, in days.</summary>
    public const int WindowDays = 90;

    /// <summary>The most unmapped names the report lists.</summary>
    public const int MaxUnmapped = 200;
}

/// <summary>
/// Makes the report of the mapping from the sightings, the mapping and the roles. The holders and the tenants without the role are counted tenant by tenant (the query filter stays on), so a read
/// costs one pass over the active tenants: it is a host operation read by a person, not a request path.
/// </summary>
public sealed class GroupMappingReportService
{
    private readonly IGroupSightingStore _sightings;
    private readonly IIdentityStore _store;
    private readonly IHostStore _host;
    private readonly IdentityOptions _options;
    private readonly TimeProvider _time;
    private readonly IActiveTenantList? _tenants;

    /// <summary>Creates the service.</summary>
    public GroupMappingReportService(IGroupSightingStore sightings, IIdentityStore store, IHostStore host, IdentityOptions options, TimeProvider time, IActiveTenantList? tenants = null)
    {
        ArgumentNullException.ThrowIfNull(sightings);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _sightings = sightings;
        _store = store;
        _host = host;
        _options = options;
        _time = time;
        _tenants = tenants;
    }

    /// <summary>Makes the report.</summary>
    public async Task<GroupMappingReport> GetAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var since = await _sightings.EnsureSinceAsync(now, cancellationToken).ConfigureAwait(false);
        var window = now - TimeSpan.FromDays(GroupMappingReport.WindowDays);
        var all = await _sightings.ListAsync(cancellationToken).ConfigureAwait(false);
        var groups = all.Where(s => s.Kind == GroupSightingKinds.Group && s.LastSeenAt is { } seen && seen >= window).ToDictionary(static s => s.Name, StringComparer.Ordinal);

        var tenantRoles = await CountTenantRolesAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<GroupMappingRow>();
        foreach (var (group, role) in _options.GroupRoles.TenantRoles.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            var (holders, without) = tenantRoles.GetValueOrDefault(role);
            rows.Add(new GroupMappingRow(group, role, "tenant", holders, _tenants is null ? null : without, groups.TryGetValue(group, out var sighting) ? sighting.LastSeenAt : null));
        }

        foreach (var (group, role) in _options.GroupRoles.HostRoles.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            var holders = await CountHostHoldersAsync(role, cancellationToken).ConfigureAwait(false);
            rows.Add(new GroupMappingRow(group, role, "host", holders, null, groups.TryGetValue(group, out var sighting) ? sighting.LastSeenAt : null));
        }

        var mapped = _options.GroupRoles.TenantRoles.Keys.Concat(_options.GroupRoles.HostRoles.Keys).ToHashSet(StringComparer.Ordinal);
        var unmapped = groups.Values.Where(s => !mapped.Contains(s.Name)).OrderByDescending(static s => s.LastSeenAt).ThenBy(static s => s.Name, StringComparer.Ordinal).ToList();
        var noClaim = all.FirstOrDefault(s => s.Kind == GroupSightingKinds.NoClaim && s.LastSeenAt is { } seen && seen >= window);

        IReadOnlyList<ExternalGrantRowReport>? external = null;
        if (_options.ExternalGrants.Enabled)
        {
            var answers = all.Where(s => s.Kind == GroupSightingKinds.External).ToDictionary(static s => s.Name, StringComparer.Ordinal);
            external =
            [
                .. _options.ExternalGrants.Mapping.Select(row =>
                {
                    var key = ExternalKey(row.IsHost ? "host" : "tenant", row.Resource, row.Verb);
                    answers.TryGetValue(key, out var seen);
                    var allowed = seen?.LastSeenAt is { } at && at >= window ? at : (DateTimeOffset?)null;
                    return new ExternalGrantRowReport(row.Resource, row.Verb, row.IsHost ? "host" : "tenant", [.. row.Grants], seen?.Tokens ?? 0, allowed);
                }),
            ];
        }

        return new GroupMappingReport(
            since,
            rows,
            [.. unmapped.Take(GroupMappingReport.MaxUnmapped).Select(static s => new UnmappedGroup(s.Name, s.Tokens, s.LastSeenAt!.Value))],
            unmapped.Count > GroupMappingReport.MaxUnmapped,
            new TokensWithoutGroups(_options.Claims.Groups, noClaim?.Tokens ?? 0, noClaim?.LastSeenAt),
            external);
    }

    /// <summary>The key of an external row in <see cref="GroupSighting.Name"/>.</summary>
    public static string ExternalKey(string scope, string resource, string verb)
    {
        var key = string.Join('\n', scope, resource, verb);
        return key.Length > GroupSighting.MaxNameLength ? key[..GroupSighting.MaxNameLength] : key;
    }

    // For each distinct tenant role name of the mapping: the users who hold it from a mapping, across the active tenants, and the active tenants that have no such role.
    private async Task<Dictionary<string, (int Holders, int Without)>> CountTenantRolesAsync(CancellationToken cancellationToken)
    {
        var names = _options.GroupRoles.TenantRoles.Values.Distinct(StringComparer.Ordinal).ToList();
        var counts = names.ToDictionary(static n => n, static _ => (Holders: 0, Without: 0), StringComparer.Ordinal);
        if (names.Count == 0 || _tenants is null)
        {
            return counts;
        }

        foreach (var tenant in await _tenants.ListActiveAsync(cancellationToken).ConfigureAwait(false))
        {
            using var scope = AmbientTenantContext.Use(tenant);
            foreach (var name in names)
            {
                var role = name == GroupRoleOptions.Administrator
                    ? await _store.GetAdministratorRoleAsync(cancellationToken).ConfigureAwait(false)
                    : await _store.FindRoleByNameAsync(name.Trim().ToLowerInvariant(), cancellationToken).ConfigureAwait(false);
                var (holders, without) = counts[name];
                counts[name] = role is null ? (holders, without + 1) : (holders + await _store.CountGroupRoleHoldersAsync(role.Id, cancellationToken).ConfigureAwait(false), without);
            }
        }

        return counts;
    }

    private async Task<int> CountHostHoldersAsync(string name, CancellationToken cancellationToken)
    {
        var role = name == GroupRoleOptions.Administrator
            ? await _host.GetAdministratorRoleAsync(cancellationToken).ConfigureAwait(false)
            : await _host.FindRoleByNameAsync(name.Trim().ToLowerInvariant(), cancellationToken).ConfigureAwait(false);
        return role is null ? 0 : await _host.CountGroupRoleHoldersAsync(role.Id, cancellationToken).ConfigureAwait(false);
    }
}

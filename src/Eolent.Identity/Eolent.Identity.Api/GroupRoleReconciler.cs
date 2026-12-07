using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Identity.Api;

/// <summary>
/// Runs <see cref="GroupRoleService"/> for the token of a signed-in user (hub <c>spec/permissions.md</c> section 2, assignments from groups): in the user's tenant, with a <c>system</c> actor that names the
/// component and the groups in its audit entries, repeated in a new scope when a parallel reconcile of the same user won. Remembers for a short time what it reconciled last per user, so a token no newer
/// than that, whose groups call for the same roles, is answered without the database; a newer token always reaches it, so an older one arriving later cannot change anything.
/// </summary>
public sealed partial class GroupRoleReconciler
{
    private const int MaxAttempts = 3;
    private const int MaxEntries = 10_000;
    private const int MaxGroupText = 1000;

    private readonly IServiceScopeFactory _scopes;
    private readonly IdentityOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<GroupRoleReconciler> _log;
    private readonly ConcurrentDictionary<(Guid Tenant, Guid User), (string Roles, long IssuedAt, DateTimeOffset Until)> _reconciled = new();

    /// <summary>Creates the reconciler.</summary>
    public GroupRoleReconciler(IServiceScopeFactory scopes, IdentityOptions options, TimeProvider time, ILogger<GroupRoleReconciler> log)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _scopes = scopes;
        _options = options;
        _time = time;
        _log = log;
    }

    /// <summary>Whether assignments from groups are on.</summary>
    public bool Enabled => _options.GroupRoles.Enabled;

    /// <summary>Reconciles the user <paramref name="userId"/> of <paramref name="tenantId"/> with <paramref name="groups"/>, from a token issued at <paramref name="issuedAt"/> (seconds).</summary>
    public async Task ReconcileAsync(Guid tenantId, Guid userId, IReadOnlyCollection<string> groups, long issuedAt)
    {
        ArgumentNullException.ThrowIfNull(groups);
        if (!Enabled)
        {
            return;
        }

        var wanted = _options.GroupRoles.TenantRolesFor(groups);
        var names = string.Join('\n', wanted);
        var key = (tenantId, userId);
        var now = _time.GetUtcNow();
        if (_reconciled.TryGetValue(key, out var remembered) && remembered.Until > now && remembered.Roles == names && issuedAt <= remembered.IssuedAt)
        {
            return;
        }

        var mapped = string.Join(',', groups.Where(_options.GroupRoles.TenantRoles.ContainsKey).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        var context = new EventContext(tenantId, ActorType.System, null)
        {
            ActorExtensions = new Dictionary<string, string> { ["x-component"] = "identity.group-roles", ["x-group"] = mapped.Length > MaxGroupText ? mapped[..MaxGroupText] : mapped },
        };
        using var tenant = AmbientTenantContext.Use(tenantId);
        using var events = AmbientEventContext.Use(context);
        for (var attempt = 1; ; attempt++)
        {
            await using var scope = _scopes.CreateAsyncScope();
            try
            {
                if (!await scope.ServiceProvider.GetRequiredService<GroupRoleService>().ReconcileAsync(userId, wanted, issuedAt, CancellationToken.None).ConfigureAwait(false))
                {
                    return;
                }

                break;
            }
            catch (Exception failure) when (failure is ConcurrencyConflictException or UniqueViolationException)
            {
                // A parallel reconcile of the same user won: the next attempt reads what it recorded. After the last one the sign-in goes on; the next newer token reconciles.
                if (attempt >= MaxAttempts)
                {
                    LogSkipped(_log, userId, failure);
                    return;
                }
            }
        }

        var memory = _options.PrincipalCacheDuration;
        if (memory <= TimeSpan.Zero)
        {
            return;
        }

        if (_reconciled.Count >= MaxEntries)
        {
            _reconciled.Clear();
        }

        _reconciled[key] = (names, issuedAt, now + memory);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The groups of user {UserId} were not reconciled: parallel sign-ins kept winning. The next newer token reconciles them.")]
    private static partial void LogSkipped(ILogger logger, Guid userId, Exception failure);
}

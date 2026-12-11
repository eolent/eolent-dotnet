using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Identity.Domain;
using Eolent.Kernel.Data;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Identity.Infrastructure;

/// <summary>Reads and writes host operators and host roles through the application's context. Host-level tables: not tenant-filtered.</summary>
public sealed class EfHostStore : IHostStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfHostStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public Task<int> CountOperatorsAsync(CancellationToken cancellationToken) => _context.Set<HostOperator>().CountAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<PrincipalStatus?> TrySaveLastSeenAsync(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (DbUpdateConcurrencyException)
        {
            // The parallel requests of one person both found the interval passed and wrote; the other one won. The time is advisory, but the row changed under this request (a disable is one way), so the status is read again.
            return await _context.Set<HostOperator>().AsNoTracking().Where(e => e.Id == id).Select(static e => (PrincipalStatus?)e.Status).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? PrincipalStatus.Disabled;
        }
    }

    /// <inheritdoc />
    public Task<HostOperator?> GetOperatorAsync(Guid id, CancellationToken cancellationToken) => _context.Set<HostOperator>().SingleOrDefaultAsync(e => e.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<HostOperator>> GetOperatorsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var wanted = ids.ToList();
        return await _context.Set<HostOperator>().AsNoTracking().Where(e => wanted.Contains(e.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<HostOperator?> FindOperatorAsync(string issuer, string subject, CancellationToken cancellationToken)
        => _context.Set<HostOperator>().SingleOrDefaultAsync(e => e.Issuer == issuer && e.Subject == subject, cancellationToken);

    /// <inheritdoc />
    public async Task<HostOperatorPage> ListOperatorsAsync(int limit, IdentityPosition? after, CancellationToken cancellationToken)
    {
        IQueryable<HostOperator> items = _context.Set<HostOperator>().AsNoTracking();
        if (after is not null)
        {
            var (at, id) = (after.CreatedAt, after.Id);
            items = items.Where(e => e.CreatedAt < at || (e.CreatedAt == at && e.Id.CompareTo(id) < 0));
        }

        var rows = await items.OrderByDescending(static e => e.CreatedAt).ThenByDescending(static e => e.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new HostOperatorPage(rows.Take(limit).ToList(), rows.Count > limit);
    }

    /// <inheritdoc />
    public void AddOperator(HostOperator hostOperator)
    {
        ArgumentNullException.ThrowIfNull(hostOperator);
        _context.Set<HostOperator>().Add(hostOperator);
    }

    /// <inheritdoc />
    public Task<HostRole?> GetRoleAsync(Guid id, CancellationToken cancellationToken) => _context.Set<HostRole>().SingleOrDefaultAsync(e => e.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<HostRole?> FindRoleByNameAsync(string normalizedName, CancellationToken cancellationToken) => _context.Set<HostRole>().SingleOrDefaultAsync(e => e.NormalizedName == normalizedName, cancellationToken);

    /// <inheritdoc />
    public Task<HostRole?> GetAdministratorRoleAsync(CancellationToken cancellationToken) => _context.Set<HostRole>().SingleOrDefaultAsync(e => e.IsAdministrator, cancellationToken);

    /// <inheritdoc />
    public async Task<HostRolePage> ListRolesAsync(int limit, IdentityPosition? after, CancellationToken cancellationToken)
    {
        IQueryable<HostRole> items = _context.Set<HostRole>().AsNoTracking();
        if (after is not null)
        {
            var (at, id) = (after.CreatedAt, after.Id);
            items = items.Where(e => e.CreatedAt < at || (e.CreatedAt == at && e.Id.CompareTo(id) < 0));
        }

        var rows = await items.OrderByDescending(static e => e.CreatedAt).ThenByDescending(static e => e.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new HostRolePage(rows.Take(limit).ToList(), rows.Count > limit);
    }

    /// <inheritdoc />
    public void AddRole(HostRole role)
    {
        ArgumentNullException.ThrowIfNull(role);
        _context.Set<HostRole>().Add(role);
    }

    /// <inheritdoc />
    public void RemoveRole(HostRole role)
    {
        ArgumentNullException.ThrowIfNull(role);
        _context.Set<HostRole>().Remove(role);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<HostRoleGrant>> GetGrantsAsync(Guid roleId, CancellationToken cancellationToken)
        => await _context.Set<HostRoleGrant>().Where(e => e.RoleId == roleId).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<HostRoleGrant>> GetGrantsOfRolesAsync(IReadOnlyCollection<Guid> roleIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(roleIds);
        var wanted = roleIds.ToList();
        return await _context.Set<HostRoleGrant>().AsNoTracking().Where(e => wanted.Contains(e.RoleId)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void AddGrant(HostRoleGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        _context.Set<HostRoleGrant>().Add(grant);
    }

    /// <inheritdoc />
    public void RemoveGrant(HostRoleGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        _context.Set<HostRoleGrant>().Remove(grant);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<HostRoleAssignment>> GetAssignmentsOfOperatorAsync(Guid operatorId, CancellationToken cancellationToken)
        => await _context.Set<HostRoleAssignment>().Where(e => e.OperatorId == operatorId).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<HostRoleAssignment>> GetAssignmentsOfOperatorsAsync(IReadOnlyCollection<Guid> operatorIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operatorIds);
        var wanted = operatorIds.ToList();
        return await _context.Set<HostRoleAssignment>().AsNoTracking().Where(e => wanted.Contains(e.OperatorId)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<int> CountAssignmentsOfRoleAsync(Guid roleId, CancellationToken cancellationToken) => _context.Set<HostRoleAssignment>().CountAsync(e => e.RoleId == roleId, cancellationToken);

    /// <inheritdoc />
    public Task<int> CountActiveHoldersOfRoleAsync(Guid roleId, CancellationToken cancellationToken)
        => (from assignment in _context.Set<HostRoleAssignment>()
            join hostOperator in _context.Set<HostOperator>() on assignment.OperatorId equals hostOperator.Id
            where assignment.RoleId == roleId && hostOperator.Status == PrincipalStatus.Active
            select assignment.Id).CountAsync(cancellationToken);

    /// <inheritdoc />
    public void AddAssignment(HostRoleAssignment assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        _context.Set<HostRoleAssignment>().Add(assignment);
    }

    /// <inheritdoc />
    public void RemoveAssignment(HostRoleAssignment assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        _context.Set<HostRoleAssignment>().Remove(assignment);
    }

    /// <inheritdoc />
    public Task<HostGroupRoleRecord?> GetGroupRoleRecordAsync(Guid operatorId, CancellationToken cancellationToken)
        => _context.Set<HostGroupRoleRecord>().SingleOrDefaultAsync(e => e.OperatorId == operatorId, cancellationToken);

    /// <inheritdoc />
    public Task<int> CountGroupRoleHoldersAsync(Guid roleId, CancellationToken cancellationToken)
    {
        var quoted = $"\"{roleId}\"";
        return _context.Set<HostGroupRoleRecord>().CountAsync(e => e.Roles.Contains(quoted), cancellationToken);
    }

    /// <inheritdoc />
    public void AddGroupRoleRecord(HostGroupRoleRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        _context.Set<HostGroupRoleRecord>().Add(record);
    }

    /// <inheritdoc />
    public async Task<EffectiveGrants> GetEffectiveGrantsAsync(Guid operatorId, CancellationToken cancellationToken)
    {
        var active = await _context.Set<HostOperator>().AsNoTracking().AnyAsync(e => e.Id == operatorId && e.Status == PrincipalStatus.Active, cancellationToken).ConfigureAwait(false);
        if (!active)
        {
            return new EffectiveGrants(false, new HashSet<string>());
        }

        var roles = await (from assignment in _context.Set<HostRoleAssignment>().AsNoTracking()
                           join role in _context.Set<HostRole>().AsNoTracking() on assignment.RoleId equals role.Id
                           where assignment.OperatorId == operatorId
                           select new { role.Id, role.IsAdministrator }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = roles.Select(static r => r.Id).ToList();
        var permissions = ids.Count == 0
            ? []
            : await _context.Set<HostRoleGrant>().AsNoTracking().Where(e => ids.Contains(e.RoleId)).Select(static e => e.Permission).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
        return new EffectiveGrants(roles.Any(static r => r.IsAdministrator), permissions.ToHashSet(StringComparer.Ordinal));
    }
}

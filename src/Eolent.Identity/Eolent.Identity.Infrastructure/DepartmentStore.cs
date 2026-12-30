using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Identity.Domain;
using Eolent.Kernel.Data;
using Eolent.Kernel.RecordAccess;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Identity.Infrastructure;

/// <summary>Reads and writes the departments through the application's context: the tenant filter of the data layer decides what exists.</summary>
public sealed class EfDepartmentStore(EolentDbContext context) : IDepartmentStore, IDepartmentNames
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<NamedDepartment>> FindActiveAsync(IReadOnlyList<string> names, IReadOnlyCollection<Guid?>? among, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(names);
        // The stored form of a name: trimmed and lower-cased, unique in the tenant.
#pragma warning disable CA1308
        var normalized = names.Select(static n => n.Trim().ToLowerInvariant()).ToList();
#pragma warning restore CA1308
        var found = context.Set<Department>().AsNoTracking().Where(d => d.IsActive && normalized.Contains(d.NormalizedName));
        if (among is not null)
        {
            var ids = among.OfType<Guid>().ToList();
            found = found.Where(d => ids.Contains(d.Id));
        }

        return await found.Select(static d => new NamedDepartment(d.Id, d.NormalizedName)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<Department?> GetAsync(Guid id, CancellationToken cancellationToken) => context.Set<Department>().SingleOrDefaultAsync(e => e.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<Department?> FindByNameAsync(string normalizedName, CancellationToken cancellationToken) => context.Set<Department>().SingleOrDefaultAsync(e => e.NormalizedName == normalizedName, cancellationToken);

    /// <inheritdoc />
    public async Task<(IReadOnlyList<Department> Items, bool HasMore)> ListAsync(int limit, IdentityPosition? after, CancellationToken cancellationToken)
    {
        IQueryable<Department> items = context.Set<Department>().AsNoTracking();
        if (after is not null)
        {
            var (at, id) = (after.CreatedAt, after.Id);
            items = items.Where(e => e.CreatedAt < at || (e.CreatedAt == at && e.Id.CompareTo(id) < 0));
        }

        var rows = await items.OrderByDescending(static e => e.CreatedAt).ThenByDescending(static e => e.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return (rows.Take(limit).ToList(), rows.Count > limit);
    }

    /// <inheritdoc />
    public Task<int> CountAsync(CancellationToken cancellationToken) => context.Set<Department>().CountAsync(cancellationToken);

    /// <inheritdoc />
    public void Add(Department department) => context.Set<Department>().Add(department);

    /// <inheritdoc />
    public async Task<IReadOnlyList<DepartmentMember>> MembersAsync(Guid departmentId, CancellationToken cancellationToken)
        => await context.Set<DepartmentMember>().AsNoTracking().Where(e => e.DepartmentId == departmentId).OrderBy(static e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<DepartmentMember?> FindMemberAsync(Guid departmentId, Guid principalId, CancellationToken cancellationToken)
        => context.Set<DepartmentMember>().SingleOrDefaultAsync(e => e.DepartmentId == departmentId && e.PrincipalId == principalId, cancellationToken);

    /// <inheritdoc />
    public void AddMember(DepartmentMember member) => context.Set<DepartmentMember>().Add(member);

    /// <inheritdoc />
    public void RemoveMember(DepartmentMember member) => context.Set<DepartmentMember>().Remove(member);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Department>> ActiveDepartmentsOfAsync(Guid principalId, CancellationToken cancellationToken)
    {
        var members = context.Set<DepartmentMember>().Where(m => m.PrincipalId == principalId).Select(static m => m.DepartmentId);
        return await context.Set<Department>().AsNoTracking().Where(d => d.IsActive && members.Contains(d.Id)).OrderBy(static d => d.Name).ToListAsync(cancellationToken).ConfigureAwait(false);
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Domain;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.RecordAccess;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Validation;
using FluentValidation;

namespace Eolent.Identity.Application;

/// <summary>The body of a department to create.</summary>
/// <param name="Name">The name.</param>
public sealed record CreateDepartment(string Name);

/// <summary>The rules of a new department.</summary>
public sealed class CreateDepartmentValidator : AbstractValidator<CreateDepartment>
{
    /// <summary>Creates the validator.</summary>
    public CreateDepartmentValidator() => RuleFor(static e => e.Name).NotEmpty().MaximumLength(IdentityLimits.RoleNameLength);
}

/// <summary>The data of the departments.</summary>
public interface IDepartmentStore
{
    /// <summary>One department, or null.</summary>
    Task<Department?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>A department by its normalized name, or null.</summary>
    Task<Department?> FindByNameAsync(string normalizedName, CancellationToken cancellationToken);

    /// <summary>A page of departments, newest first.</summary>
    Task<(IReadOnlyList<Department> Items, bool HasMore)> ListAsync(int limit, IdentityPosition? after, CancellationToken cancellationToken);

    /// <summary>How many departments the tenant has.</summary>
    Task<int> CountAsync(CancellationToken cancellationToken);

    /// <summary>Adds a department.</summary>
    void Add(Department department);

    /// <summary>The members of a department.</summary>
    Task<IReadOnlyList<DepartmentMember>> MembersAsync(Guid departmentId, CancellationToken cancellationToken);

    /// <summary>One membership, or null.</summary>
    Task<DepartmentMember?> FindMemberAsync(Guid departmentId, Guid principalId, CancellationToken cancellationToken);

    /// <summary>Adds a membership.</summary>
    void AddMember(DepartmentMember member);

    /// <summary>Removes a membership.</summary>
    void RemoveMember(DepartmentMember member);

    /// <summary>The active departments a principal belongs to.</summary>
    Task<IReadOnlyList<Department>> ActiveDepartmentsOfAsync(Guid principalId, CancellationToken cancellationToken);
}

/// <summary>The departments of a tenant and who belongs to them (spec/record-access.md section 5).</summary>
public sealed class DepartmentService(IDepartmentStore store, IIdentityStore identity, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, ITenantContext tenant, DepartmentMembershipCache cache, ICallerAccessor callers) : IDepartmentMembership
{
    internal const string NameTaken = "Identity.Departments.NameTaken";

    /// <summary>Creates a department; the name is unique in the tenant, in any case.</summary>
    public async Task<Department> CreateAsync(CreateDepartment request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var name = (request.Name ?? string.Empty).Trim();
        new CreateDepartmentValidator().Validate(new CreateDepartment(name)).ThrowIfInvalid();
        await EnsureNameFreeAsync(name, null, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var department = new Department { Id = ids.NewId(), Name = name, NormalizedName = Normalize(name), IsActive = true, CreatedAt = now, UpdatedAt = now };
        store.Add(department);
        await CommitNamedAsync(name, cancellationToken).ConfigureAwait(false);
        return department;
    }

    /// <summary>One department of the tenant; not found when there is none.</summary>
    public async Task<Department> GetAsync(Guid id, CancellationToken cancellationToken)
        => await store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>A page of departments.</summary>
    public Task<(IReadOnlyList<Department> Items, bool HasMore)> ListAsync(int limit, IdentityPosition? after, CancellationToken cancellationToken) => store.ListAsync(limit, after, cancellationToken);

    /// <summary>How many departments the tenant has.</summary>
    public Task<int> CountAsync(CancellationToken cancellationToken) => store.CountAsync(cancellationToken);

    /// <summary>Renames a department or switches it on or off (a merge patch: null leaves a value alone).</summary>
    public async Task UpdateAsync(Department department, string? name, bool? isActive, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(department);
        if (name is not null)
        {
            var trimmed = name.Trim();
            new CreateDepartmentValidator().Validate(new CreateDepartment(trimmed)).ThrowIfInvalid();
            await EnsureNameFreeAsync(trimmed, department.Id, cancellationToken).ConfigureAwait(false);
            department.Name = trimmed;
            department.NormalizedName = Normalize(trimmed);
        }

        if (isActive is { } active)
        {
            department.IsActive = active;
        }

        department.UpdatedAt = time.GetUtcNow();
        await CommitNamedAsync(department.Name, cancellationToken).ConfigureAwait(false);
        cache.Clear();
    }

    // The check of the name is read-then-write: two requests with the same name that pass it together are decided by the unique index, which is the same answer.
    private async Task CommitNamedAsync(string name, CancellationToken cancellationToken)
    {
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            throw EolentException.Of(NameTaken, 409, ("name", name));
        }
    }

    /// <summary>The members of a department.</summary>
    public Task<IReadOnlyList<DepartmentMember>> MembersAsync(Guid departmentId, CancellationToken cancellationToken) => store.MembersAsync(departmentId, cancellationToken);

    /// <summary>Makes a user a member; one that is a member already is left as it is.</summary>
    public async Task AddMemberAsync(Department department, Guid principalId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(department);
        _ = await identity.GetPrincipalAsync(principalId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        if (await store.FindMemberAsync(department.Id, principalId, cancellationToken).ConfigureAwait(false) is not null)
        {
            return;
        }

        store.AddMember(new DepartmentMember { Id = ids.NewId(), DepartmentId = department.Id, PrincipalId = principalId });
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // A concurrent request made the same membership: it is left as it is.
        }

        cache.Clear();
    }

    /// <summary>Takes a user out of a department; one that is not a member changes nothing.</summary>
    public async Task RemoveMemberAsync(Department department, Guid principalId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(department);
        if (await store.FindMemberAsync(department.Id, principalId, cancellationToken).ConfigureAwait(false) is not { } member)
        {
            return;
        }

        store.RemoveMember(member);
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        cache.Clear();
    }

    /// <summary>The active departments of the caller: what <c>GET /api/v1/me/departments</c> shows.</summary>
    public async Task<IReadOnlyList<Department>> MineAsync(CancellationToken cancellationToken)
    {
        var caller = callers.Current ?? throw EolentException.Unauthenticated();
        var user = caller.Kind == PrincipalKind.Agent ? caller.OnBehalfOf : caller.Id;
        return user is { } id ? await store.ActiveDepartmentsOfAsync(id, cancellationToken).ConfigureAwait(false) : [];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> ActiveDepartmentsOfAsync(Guid userId, CancellationToken cancellationToken)
    {
        var key = (tenant.RequireTenantId(), userId);
        if (cache.TryGet(key, out var cached))
        {
            return cached;
        }

        var departments = await store.ActiveDepartmentsOfAsync(userId, cancellationToken).ConfigureAwait(false);
        var ids = departments.Select(static d => d.Id).ToList();
        cache.Set(key, ids);
        return ids;
    }

    /// <inheritdoc />
    public async Task<bool> IsActiveAsync(Guid departmentId, CancellationToken cancellationToken)
        => await store.GetAsync(departmentId, cancellationToken).ConfigureAwait(false) is { IsActive: true };

    private static string Normalize(string name) => name.Trim().ToLowerInvariant();

    private async Task EnsureNameFreeAsync(string name, Guid? self, CancellationToken cancellationToken)
    {
        var existing = await store.FindByNameAsync(Normalize(name), cancellationToken).ConfigureAwait(false);
        if (existing is not null && existing.Id != self)
        {
            throw EolentException.Of(NameTaken, 409, ("name", name));
        }
    }
}

/// <summary>The departments of a person, kept for at most 30 seconds (the bound of spec/record-access.md is 60); a change in this process drops it at once.</summary>
public sealed class DepartmentMembershipCache(TimeProvider time)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<(Guid Tenant, Guid User), (DateTimeOffset Expires, IReadOnlyList<Guid> Departments)> _entries = new();

    /// <summary>The kept departments, when they are still fresh.</summary>
    public bool TryGet((Guid Tenant, Guid User) key, out IReadOnlyList<Guid> departments)
    {
        if (_entries.TryGetValue(key, out var entry) && entry.Expires > time.GetUtcNow())
        {
            departments = entry.Departments;
            return true;
        }

        departments = [];
        return false;
    }

    /// <summary>Keeps the departments of a person.</summary>
    public void Set((Guid Tenant, Guid User) key, IReadOnlyList<Guid> departments) => _entries[key] = (time.GetUtcNow() + Lifetime, departments);

    /// <summary>Forgets everything: a department or a membership changed.</summary>
    public void Clear() => _entries.Clear();
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;

namespace Eolent.Kernel.RecordAccess;

/// <summary>A row of an entity whose rule is <c>person</c>: it belongs to one user (spec/record-access.md). The column is nullable: a row that existed before the entity became owned has no owner.</summary>
public interface IOwnedByPerson
{
    /// <summary>The user the row belongs to; set by the data layer to the caller when the row is added.</summary>
    Guid? OwnerUserId { get; set; }
}

/// <summary>A row of an entity whose rule is <c>department</c>: it belongs to one department. Nullable for the same reason as <see cref="IOwnedByPerson"/>.</summary>
public interface IOwnedByDepartment
{
    /// <summary>The department the row belongs to.</summary>
    Guid? DepartmentId { get; set; }
}

/// <summary>Who the caller of the current request is, to the record access filter: the user, the departments, and what it may see and change of each owned entity.</summary>
public sealed class RecordScope
{
    /// <summary>A scope that sees every row of every owned entity: for code with no caller that says so explicitly (a job, a migration).</summary>
    public static RecordScope System { get; } = new(null, [], new HashSet<string>(), new HashSet<string>(), isSystem: true);

    private readonly Errors.EolentUnavailableException? _unresolved;
    private readonly Guid? _userId;
    private readonly IReadOnlyList<Guid?> _departmentIds;
    private readonly IReadOnlySet<string> _readAll;
    private readonly IReadOnlySet<string> _writeAll;

    /// <summary>Creates the scope of a caller.</summary>
    public RecordScope(Guid? userId, IReadOnlyList<Guid> departmentIds, IReadOnlySet<string> readAll, IReadOnlySet<string> writeAll, bool isSystem = false)
    {
        _userId = userId;
        _departmentIds = [.. departmentIds.Select(static d => (Guid?)d)];
        _readAll = readAll;
        _writeAll = writeAll;
        IsSystem = isSystem;
    }

    private RecordScope(Errors.EolentUnavailableException unresolved)
    {
        _unresolved = unresolved;
        _departmentIds = [];
        _readAll = new HashSet<string>();
        _writeAll = new HashSet<string>();
    }

    /// <summary>
    /// A scope that could not be resolved because a source of the caller's grants (an external permission service) did not answer. A request that touches no owned entity never reads it, so it is served
    /// (an Everyone permission passes with the source down); the first read of it, by the filter of an owned entity, fails with <c>503 Eolent.Unavailable</c>, never with a wider or a narrower answer.
    /// </summary>
    public static RecordScope Unresolved(Errors.EolentUnavailableException cause) => new(cause ?? throw new ArgumentNullException(nameof(cause)));

    /// <summary>The user, or null when the caller is not a user.</summary>
    public Guid? UserId => _unresolved is null ? _userId : throw Unavailable();

    /// <summary>The active departments the user belongs to (nullable items so that a nullable column compares directly).</summary>
    public IReadOnlyList<Guid?> DepartmentIds => _unresolved is null ? _departmentIds : throw Unavailable();

    /// <summary>The entities (<c>Module.Entity</c>) whose rows the caller sees all of.</summary>
    public IReadOnlySet<string> ReadAll => _unresolved is null ? _readAll : throw Unavailable();

    /// <summary>The entities (<c>Module.Entity</c>) whose rows the caller may change and give away although they are not its own.</summary>
    public IReadOnlySet<string> WriteAll => _unresolved is null ? _writeAll : throw Unavailable();

    /// <summary>True for <see cref="System"/>.</summary>
    public bool IsSystem { get; }

    /// <summary>Whether the caller sees every row of the entity.</summary>
    public bool SeesAll(string entity) => IsSystem || ReadAll.Contains(entity);

    /// <summary>Whether the caller may change every row it sees of the entity.</summary>
    public bool WritesAll(string entity) => IsSystem || WriteAll.Contains(entity);

    private Errors.EolentUnavailableException Unavailable() => new(_unresolved!.Message, _unresolved);
}

/// <summary>The scope of the current request, job or handler. No scope means the caller sees no owned row (ADR 0034 R1: the filter fails closed).</summary>
public static class AmbientRecordScope
{
    private static readonly AsyncLocal<RecordScope?> Value = new();

    /// <summary>The scope that is current, or null.</summary>
    public static RecordScope? Current => Value.Value;

    /// <summary>Makes <paramref name="scope"/> current until the returned object is disposed.</summary>
    public static IDisposable Use(RecordScope? scope)
    {
        var previous = Value.Value;
        Value.Value = scope;
        return new Restore(previous);
    }

    /// <summary>The explicit system context: every owned row is visible. Name the reason at the call site; nothing else switches the filter off.</summary>
    public static IDisposable UseSystem() => Use(RecordScope.System);

    private sealed class Restore(RecordScope? previous) : IDisposable
    {
        public void Dispose() => Value.Value = previous;
    }
}

/// <summary>The departments a user belongs to. The identity module implements it; without it nobody belongs to a department.</summary>
public interface IDepartmentMembership
{
    /// <summary>The ids of the active departments of <paramref name="userId"/> in the current tenant.</summary>
    Task<IReadOnlyList<Guid>> ActiveDepartmentsOfAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>Whether the tenant has an active department with this id.</summary>
    Task<bool> IsActiveAsync(Guid departmentId, CancellationToken cancellationToken);
}

/// <summary>A department found by its name.</summary>
/// <param name="Id">Its id.</param>
/// <param name="Name">The text it was matched by.</param>
public sealed record NamedDepartment(Guid Id, string Name);

/// <summary>Finds departments by name, for input that carries names and not ids (an import). The identity module implements it; without it no name is known.</summary>
public interface IDepartmentNames
{
    /// <summary>
    /// The active departments of the current tenant whose name is one of <paramref name="names"/>, compared trimmed and without case; with <paramref name="among"/> only those with one of these ids.
    /// One question to the database for all the names. Who may name which department is the caller's to say, through <paramref name="among"/>.
    /// </summary>
    Task<IReadOnlyList<NamedDepartment>> FindActiveAsync(IReadOnlyList<string> names, IReadOnlyCollection<Guid?>? among, CancellationToken cancellationToken);
}

/// <summary>The membership of an application without the identity module: nobody belongs to a department and none exists.</summary>
public sealed class NoDepartments : IDepartmentMembership
{
    /// <inheritdoc />
    public Task<IReadOnlyList<Guid>> ActiveDepartmentsOfAsync(Guid userId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>([]);

    /// <inheritdoc />
    public Task<bool> IsActiveAsync(Guid departmentId, CancellationToken cancellationToken) => Task.FromResult(false);
}

/// <summary>What a use case asks before it stores the owner of a record (spec/record-access.md section 4). The refusals are the contract's.</summary>
public static class RecordOwnership
{
    private static Errors.EolentValidationException Item(string code) => new([new Errors.ValidationItem(code, "/departmentId")]);

    /// <summary>
    /// The department of a new record: the one named when the caller may name it (an active department it belongs to, any active one with <c>WriteAll</c>), else the only one the caller belongs to.
    /// A department the caller may not name is the same answer as one that does not exist; naming none with no department or with several is <c>Required</c>.
    /// </summary>
    public static async Task<Guid> ChooseDepartmentAsync(IDepartmentMembership departments, string entity, Guid? requested, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(departments);
        var scope = AmbientRecordScope.Current;
        if (requested is not { } id)
        {
            return scope?.DepartmentIds is [{ } only] ? only : throw Item("Eolent.Validation.Required");
        }

        var may = scope is not null && (scope.WritesAll(entity) || scope.DepartmentIds.Contains(id));
        if (!may || !await departments.IsActiveAsync(id, cancellationToken).ConfigureAwait(false))
        {
            throw Item("Eolent.Validation.UnknownValue");
        }

        return id;
    }

    /// <summary>A record is given to another department: needs <c>WriteAll</c> (403 without it), and the department must be an active one (the same refusal as at creation).</summary>
    public static async Task CheckGiveAwayAsync(IDepartmentMembership departments, string entity, Guid? target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(departments);
        if (AmbientRecordScope.Current?.WritesAll(entity) != true)
        {
            throw Errors.EolentException.Forbidden();
        }

        if (target is not { } id)
        {
            throw Item("Eolent.Validation.Required");
        }

        if (!await departments.IsActiveAsync(id, cancellationToken).ConfigureAwait(false))
        {
            throw Item("Eolent.Validation.UnknownValue");
        }
    }
}

/// <summary>Builds the <see cref="RecordScope"/> of a caller.</summary>
public interface IRecordScopeResolver
{
    /// <summary>Whether any installed entity is owned; when none is, nothing needs resolving.</summary>
    bool AnyOwnedEntity { get; }

    /// <summary>The scope of <paramref name="caller"/>.</summary>
    Task<RecordScope> ResolveAsync(Caller caller, CancellationToken cancellationToken);
}

/// <summary>The default resolver: the user is the caller (an agent acts for its user), the departments come from <see cref="IDepartmentMembership"/>, and ReadAll and WriteAll from the permission checker.</summary>
public sealed class RecordScopeResolver(IModuleCatalog catalog, IPermissionChecker permissions, IDepartmentMembership? membership = null) : IRecordScopeResolver
{
    private readonly IReadOnlyList<(string Entity, ManifestRecordAccess Access)> _owned =
    [
        .. catalog.Manifests.SelectMany(static m => m.Entities.Where(static e => e.RecordAccess is not null).Select(e => ($"{m.Name}.{e.Name}", e.RecordAccess!))),
    ];

    /// <inheritdoc />
    public bool AnyOwnedEntity => _owned.Count > 0;

    /// <summary>The user a caller's records belong to: the user itself, or the user an agent acts for; null for a host principal (it has no user record in the tenant). This is the id <c>ownerUserId</c> carries and <c>GET /api/v1/me/access</c> returns as <c>userId</c>.</summary>
    public static Guid? UserOf(Caller caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return caller.Kind switch
        {
            PrincipalKind.User => caller.Id,
            PrincipalKind.Agent => caller.OnBehalfOf,
            _ => (Guid?)null,
        };
    }

    /// <inheritdoc />
    public async Task<RecordScope> ResolveAsync(Caller caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var user = UserOf(caller);
        var read = new HashSet<string>(StringComparer.Ordinal);
        var write = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (entity, access) in _owned)
        {
            if (await permissions.HasAsync(caller, access.ReadAll, cancellationToken).ConfigureAwait(false))
            {
                read.Add(entity);
            }

            if (await permissions.HasAsync(caller, access.WriteAll, cancellationToken).ConfigureAwait(false))
            {
                write.Add(entity);
            }
        }

        IReadOnlyList<Guid> departments = [];
        if (user is { } id && membership is not null && _owned.Any(static o => o.Access.Rule == RecordRule.Department))
        {
            departments = await membership.ActiveDepartmentsOfAsync(id, cancellationToken).ConfigureAwait(false);
        }

        return new RecordScope(user, departments, read, write);
    }
}

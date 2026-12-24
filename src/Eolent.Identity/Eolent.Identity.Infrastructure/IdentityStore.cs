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

/// <summary>The tables of the module. The application's migrations create them from the combined model (modules ship no migrations).</summary>
public sealed class IdentityModel : IModuleModel
{
    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<Principal>(entity =>
        {
            entity.ToTable("identity_principals");
            entity.HasKey(static e => e.Id);
            entity.Property(static e => e.Id).ValueGeneratedNever();
            entity.Property(static e => e.Kind).HasMaxLength(20).IsRequired();
            entity.Property(static e => e.Issuer).HasMaxLength(500);
            entity.Property(static e => e.Subject).HasMaxLength(500);
            entity.Property(static e => e.Email).HasMaxLength(IdentityLimits.EmailLength).IsRequired();
            entity.Property(static e => e.DisplayName).HasMaxLength(IdentityLimits.DisplayNameLength);
            entity.Property(static e => e.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
            entity.Property(static e => e.Source).HasMaxLength(20).IsRequired();
            entity.HasIndex(static e => new { e.TenantId, e.Email }).IsUnique();

            // Unique once the principal is bound to the identity provider, per tenant: one person has one principal in each tenant it belongs to. Two invited principals (both null) never collide (the SQL Server
            // provider filters a unique index on nullable columns, PostgreSQL does not compare nulls).
            entity.HasIndex(static e => new { e.TenantId, e.Issuer, e.Subject }).IsUnique();
            entity.HasIndex(static e => new { e.TenantId, e.CreatedAt });
        });
        modelBuilder.Entity<Role>(entity =>
        {
            entity.ToTable("identity_roles");
            entity.HasKey(static e => e.Id);
            entity.Property(static e => e.Id).ValueGeneratedNever();
            entity.Property(static e => e.Name).HasMaxLength(IdentityLimits.RoleNameLength).IsRequired();
            entity.Property(static e => e.NormalizedName).HasMaxLength(IdentityLimits.RoleNameLength).IsRequired();
            entity.Property(static e => e.Description).HasMaxLength(IdentityLimits.DescriptionLength);
            entity.HasIndex(static e => new { e.TenantId, e.NormalizedName }).IsUnique();
            entity.HasIndex(static e => new { e.TenantId, e.CreatedAt });
        });
        modelBuilder.Entity<Department>(entity =>
        {
            entity.ToTable("identity_departments");
            entity.HasKey(static e => e.Id);
            entity.Property(static e => e.Id).ValueGeneratedNever();
            entity.Property(static e => e.Name).HasMaxLength(IdentityLimits.RoleNameLength).IsRequired();
            entity.Property(static e => e.NormalizedName).HasMaxLength(IdentityLimits.RoleNameLength).IsRequired();
            entity.HasIndex(static e => new { e.TenantId, e.NormalizedName }).IsUnique();
            entity.HasIndex(static e => new { e.TenantId, e.CreatedAt });
        });
        modelBuilder.Entity<DepartmentMember>(entity =>
        {
            entity.ToTable("identity_department_members");
            entity.HasKey(static e => e.Id);
            entity.Property(static e => e.Id).ValueGeneratedNever();
            entity.HasIndex(static e => new { e.TenantId, e.DepartmentId, e.PrincipalId }).IsUnique();
            entity.HasIndex(static e => new { e.TenantId, e.PrincipalId });
        });
        modelBuilder.Entity<RoleGrant>(entity =>
        {
            entity.ToTable("identity_role_grants");
            entity.HasKey(static e => e.Id);
            entity.Property(static e => e.Id).ValueGeneratedNever();
            entity.Property(static e => e.Permission).HasMaxLength(200).IsRequired();
            entity.HasIndex(static e => new { e.RoleId, e.Permission }).IsUnique();
        });
        modelBuilder.Entity<HostOperator>(entity =>
        {
            entity.ToTable("identity_host_operators");
            entity.HasKey(static e => e.Id);
            entity.Property(static e => e.Id).ValueGeneratedNever();
            entity.Property(static e => e.Issuer).HasMaxLength(500).IsRequired();
            entity.Property(static e => e.Subject).HasMaxLength(500).IsRequired();
            entity.Property(static e => e.DisplayName).HasMaxLength(IdentityLimits.DisplayNameLength);
            entity.Property(static e => e.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
            entity.HasIndex(static e => new { e.Issuer, e.Subject }).IsUnique();
            entity.HasIndex(static e => e.CreatedAt);
        });
        modelBuilder.Entity<HostRole>(entity =>
        {
            entity.ToTable("identity_host_roles");
            entity.HasKey(static e => e.Id);
            entity.Property(static e => e.Id).ValueGeneratedNever();
            entity.Property(static e => e.Name).HasMaxLength(IdentityLimits.RoleNameLength).IsRequired();
            entity.Property(static e => e.NormalizedName).HasMaxLength(IdentityLimits.RoleNameLength).IsRequired();
            entity.Property(static e => e.Description).HasMaxLength(IdentityLimits.DescriptionLength);
            entity.HasIndex(static e => e.NormalizedName).IsUnique();
            entity.HasIndex(static e => e.CreatedAt);
        });
        modelBuilder.Entity<HostRoleGrant>(entity =>
        {
            entity.ToTable("identity_host_role_grants");
            entity.HasKey(static e => e.Id);
            entity.Property(static e => e.Id).ValueGeneratedNever();
            entity.Property(static e => e.Permission).HasMaxLength(200).IsRequired();
            entity.HasIndex(static e => new { e.RoleId, e.Permission }).IsUnique();
        });
        modelBuilder.Entity<HostRoleAssignment>(entity =>
        {
            entity.ToTable("identity_host_role_assignments");
            entity.HasKey(static e => e.Id);
            entity.Property(static e => e.Id).ValueGeneratedNever();
            entity.HasIndex(static e => new { e.OperatorId, e.RoleId }).IsUnique();
            entity.HasIndex(static e => e.RoleId);
        });
        modelBuilder.Entity<RoleAssignment>(entity =>
        {
            entity.ToTable("identity_role_assignments");
            entity.HasKey(static e => e.Id);
            entity.Property(static e => e.Id).ValueGeneratedNever();
            entity.HasIndex(static e => new { e.PrincipalId, e.RoleId }).IsUnique();
            entity.HasIndex(static e => e.RoleId);
        });
        modelBuilder.Entity<HostGroupRoleRecord>(entity =>
        {
            entity.ToTable("identity_host_group_roles");
            entity.HasKey(static e => e.OperatorId);
            entity.Property(static e => e.OperatorId).ValueGeneratedNever();
            entity.Property(static e => e.Roles).IsRequired();
            entity.Property(static e => e.IssuedAt).IsConcurrencyToken();
        });
        modelBuilder.Entity<GroupSighting>(entity =>
        {
            entity.ToTable("identity_group_sightings");
            entity.HasKey(static e => new { e.Kind, e.Name });
            entity.Property(static e => e.Kind).HasMaxLength(16);
            entity.Property(static e => e.Name).HasMaxLength(GroupSighting.MaxNameLength);
            entity.HasIndex(static e => e.UpdatedAt);
        });
        modelBuilder.Entity<GroupRoleRecord>(entity =>
        {
            entity.ToTable("identity_group_roles");
            entity.HasKey(static e => e.PrincipalId);
            entity.Property(static e => e.PrincipalId).ValueGeneratedNever();
            entity.Property(static e => e.Roles).IsRequired();
            entity.Property(static e => e.IssuedAt).IsConcurrencyToken();
        });
    }
}

/// <summary>Reads and writes the module's entities through the application's context: the tenant filter of the data layer decides what exists.</summary>
public sealed class EfIdentityStore : IIdentityStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfIdentityStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public Task<Principal?> GetPrincipalAsync(Guid id, CancellationToken cancellationToken) => _context.Set<Principal>().SingleOrDefaultAsync(e => e.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Principal>> GetPrincipalsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var wanted = ids.ToList();
        return await _context.Set<Principal>().AsNoTracking().Where(e => wanted.Contains(e.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<Principal?> FindPrincipalBySubjectAsync(string issuer, string subject, CancellationToken cancellationToken)
        => _context.Set<Principal>().SingleOrDefaultAsync(e => e.Issuer == issuer && e.Subject == subject, cancellationToken);

    /// <inheritdoc />
    public Task<Principal?> FindPrincipalByEmailAsync(string email, CancellationToken cancellationToken) => _context.Set<Principal>().SingleOrDefaultAsync(e => e.Email == email, cancellationToken);

    /// <inheritdoc />
    public Task<PrincipalPage> ListPrincipalsAsync(int limit, IdentityPosition? after, IReadOnlyCollection<PrincipalStatus> statuses, string? text, CancellationToken cancellationToken)
        => ListPrincipalsAsync(limit, after, statuses, text, null, cancellationToken);

    /// <inheritdoc />
    public async Task<PrincipalPage> ListPrincipalsAsync(int limit, IdentityPosition? after, IReadOnlyCollection<PrincipalStatus> statuses, string? text, AwaitingMoveFilter? awaitingMove, CancellationToken cancellationToken)
    {
        var items = FilterPrincipals(statuses, text, awaitingMove);
        if (after is not null)
        {
            var (at, id) = (after.CreatedAt, after.Id);
            items = items.Where(e => e.CreatedAt < at || (e.CreatedAt == at && e.Id.CompareTo(id) < 0));
        }

        var rows = await items.OrderByDescending(static e => e.CreatedAt).ThenByDescending(static e => e.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PrincipalPage(rows.Take(limit).ToList(), rows.Count > limit);
    }

    /// <inheritdoc />
    public Task<int> CountPrincipalsAsync(IReadOnlyCollection<PrincipalStatus> statuses, string? text, CancellationToken cancellationToken) => CountPrincipalsAsync(statuses, text, null, cancellationToken);

    /// <inheritdoc />
    public Task<int> CountPrincipalsAsync(IReadOnlyCollection<PrincipalStatus> statuses, string? text, AwaitingMoveFilter? awaitingMove, CancellationToken cancellationToken)
        => FilterPrincipals(statuses, text, awaitingMove).CountAsync(cancellationToken);

    /// <inheritdoc />
    public void AddPrincipal(Principal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        _context.Set<Principal>().Add(principal);
    }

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
            return await _context.Set<Principal>().AsNoTracking().Where(e => e.Id == id).Select(static e => (PrincipalStatus?)e.Status).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? PrincipalStatus.Disabled;
        }
    }

    /// <inheritdoc />
    public Task<Role?> GetRoleAsync(Guid id, CancellationToken cancellationToken) => _context.Set<Role>().SingleOrDefaultAsync(e => e.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Role>> GetRolesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var wanted = ids.ToList();
        return await _context.Set<Role>().AsNoTracking().Where(e => wanted.Contains(e.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> GetActiveHolderIdsAsync(Guid roleId, int max, CancellationToken cancellationToken)
        => await (from assignment in _context.Set<RoleAssignment>().AsNoTracking()
                  join principal in _context.Set<Principal>().AsNoTracking() on assignment.PrincipalId equals principal.Id
                  where assignment.RoleId == roleId && principal.Status == PrincipalStatus.Active && principal.Kind == PrincipalKinds.User
                  orderby principal.Id
                  select principal.Id).Take(max).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<Role?> FindRoleByNameAsync(string normalizedName, CancellationToken cancellationToken) => _context.Set<Role>().SingleOrDefaultAsync(e => e.NormalizedName == normalizedName, cancellationToken);

    /// <inheritdoc />
    public Task<Role?> GetAdministratorRoleAsync(CancellationToken cancellationToken) => _context.Set<Role>().SingleOrDefaultAsync(e => e.IsAdministrator, cancellationToken);

    /// <inheritdoc />
    public async Task<RolePage> ListRolesAsync(int limit, IdentityPosition? after, CancellationToken cancellationToken)
    {
        IQueryable<Role> items = _context.Set<Role>().AsNoTracking();
        if (after is not null)
        {
            var (at, id) = (after.CreatedAt, after.Id);
            items = items.Where(e => e.CreatedAt < at || (e.CreatedAt == at && e.Id.CompareTo(id) < 0));
        }

        var rows = await items.OrderByDescending(static e => e.CreatedAt).ThenByDescending(static e => e.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new RolePage(rows.Take(limit).ToList(), rows.Count > limit);
    }

    /// <inheritdoc />
    public Task<int> CountRolesAsync(CancellationToken cancellationToken) => _context.Set<Role>().CountAsync(cancellationToken);

    /// <inheritdoc />
    public void AddRole(Role role)
    {
        ArgumentNullException.ThrowIfNull(role);
        _context.Set<Role>().Add(role);
    }

    /// <inheritdoc />
    public void RemoveRole(Role role)
    {
        ArgumentNullException.ThrowIfNull(role);
        _context.Set<Role>().Remove(role);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RoleGrant>> GetGrantsAsync(Guid roleId, CancellationToken cancellationToken)
        => await _context.Set<RoleGrant>().Where(e => e.RoleId == roleId).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<RoleGrant>> GetGrantsOfRolesAsync(IReadOnlyCollection<Guid> roleIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(roleIds);
        var wanted = roleIds.ToList();
        return await _context.Set<RoleGrant>().AsNoTracking().Where(e => wanted.Contains(e.RoleId)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void AddGrant(RoleGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        _context.Set<RoleGrant>().Add(grant);
    }

    /// <inheritdoc />
    public void RemoveGrant(RoleGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        _context.Set<RoleGrant>().Remove(grant);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RoleAssignment>> GetAssignmentsOfPrincipalAsync(Guid principalId, CancellationToken cancellationToken)
        => await _context.Set<RoleAssignment>().Where(e => e.PrincipalId == principalId).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<RoleAssignment>> GetAssignmentsOfPrincipalsAsync(IReadOnlyCollection<Guid> principalIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(principalIds);
        var wanted = principalIds.ToList();
        return await _context.Set<RoleAssignment>().AsNoTracking().Where(e => wanted.Contains(e.PrincipalId)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<int> CountAssignmentsOfRoleAsync(Guid roleId, CancellationToken cancellationToken) => _context.Set<RoleAssignment>().CountAsync(e => e.RoleId == roleId, cancellationToken);

    /// <inheritdoc />
    public Task<int> CountEnabledHoldersOfRoleAsync(Guid roleId, CancellationToken cancellationToken)
        => (from assignment in _context.Set<RoleAssignment>()
            join principal in _context.Set<Principal>() on assignment.PrincipalId equals principal.Id
            where assignment.RoleId == roleId && principal.Status != PrincipalStatus.Disabled
            select assignment.Id).CountAsync(cancellationToken);

    /// <inheritdoc />
    public Task<int> CountActiveHoldersOfRoleAsync(Guid roleId, CancellationToken cancellationToken)
        => (from assignment in _context.Set<RoleAssignment>()
            join principal in _context.Set<Principal>() on assignment.PrincipalId equals principal.Id
            where assignment.RoleId == roleId && principal.Status == PrincipalStatus.Active
            select assignment.Id).CountAsync(cancellationToken);

    /// <inheritdoc />
    public void AddAssignment(RoleAssignment assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        _context.Set<RoleAssignment>().Add(assignment);
    }

    /// <inheritdoc />
    public void RemoveAssignment(RoleAssignment assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        _context.Set<RoleAssignment>().Remove(assignment);
    }

    /// <inheritdoc />
    public Task<GroupRoleRecord?> GetGroupRoleRecordAsync(Guid principalId, CancellationToken cancellationToken)
        => _context.Set<GroupRoleRecord>().SingleOrDefaultAsync(e => e.PrincipalId == principalId, cancellationToken);

    /// <inheritdoc />
    public Task<int> CountGroupRoleHoldersAsync(Guid roleId, CancellationToken cancellationToken)
    {
        // The roles are a JSON array of quoted ids; the tenant filter of the context keeps it to the current tenant.
        var quoted = $"\"{roleId}\"";
        return _context.Set<GroupRoleRecord>().CountAsync(e => e.Roles.Contains(quoted), cancellationToken);
    }

    /// <inheritdoc />
    public void AddGroupRoleRecord(GroupRoleRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        _context.Set<GroupRoleRecord>().Add(record);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PersonName>> GetActiveUserNamesAsync(CancellationToken cancellationToken)
        => await _context.Set<Principal>().AsNoTracking().Where(static e => e.Kind == PrincipalKinds.User && e.Status == PrincipalStatus.Active).Select(static e => new PersonName(e.Id, e.DisplayName)).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<bool> IsActiveUserAsync(Guid principalId, CancellationToken cancellationToken)
        => _context.Set<Principal>().AsNoTracking().AnyAsync(e => e.Id == principalId && e.Kind == PrincipalKinds.User && e.Status == PrincipalStatus.Active, cancellationToken);

    /// <inheritdoc />
    public async Task<EffectiveGrants> GetEffectiveGrantsAsync(Guid principalId, CancellationToken cancellationToken)
    {
        var active = await _context.Set<Principal>().AsNoTracking().AnyAsync(e => e.Id == principalId && e.Status == PrincipalStatus.Active, cancellationToken).ConfigureAwait(false);
        if (!active)
        {
            return new EffectiveGrants(false, new HashSet<string>());
        }

        var roles = await (from assignment in _context.Set<RoleAssignment>().AsNoTracking()
                           join role in _context.Set<Role>().AsNoTracking() on assignment.RoleId equals role.Id
                           where assignment.PrincipalId == principalId
                           select new { role.Id, role.IsAdministrator }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = roles.Select(static r => r.Id).ToList();
        var permissions = ids.Count == 0
            ? []
            : await _context.Set<RoleGrant>().AsNoTracking().Where(e => ids.Contains(e.RoleId)).Select(static e => e.Permission).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
        return new EffectiveGrants(roles.Any(static r => r.IsAdministrator), permissions.ToHashSet(StringComparer.Ordinal));
    }

    // The status filter and the text search: the e-mail (lower case) and the display name, both compared in lower case, so PostgreSQL (case-sensitive) and SQL Server agree.
    private IQueryable<Principal> FilterPrincipals(IReadOnlyCollection<PrincipalStatus> statuses, string? text, AwaitingMoveFilter? awaitingMove)
    {
        IQueryable<Principal> items = _context.Set<Principal>().AsNoTracking();
        if (awaitingMove is not null)
        {
            // Who waits: bound to the former issuer while the rule is on. With the rule off nobody waits (the filter for the others is everybody). The database compares the text by its collation; the list shows the exact answer in each row.
            var former = awaitingMove.FormerIssuer;
            items = awaitingMove.Wanted
                ? former is null ? items.Where(static e => false) : items.Where(e => e.Issuer == former)
                : former is null ? items : items.Where(e => e.Issuer == null || e.Issuer != former);
        }

        if (statuses.Count > 0)
        {
            var wanted = statuses.ToList();
            items = items.Where(e => wanted.Contains(e.Status));
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            var needle = text.Trim().ToLowerInvariant();
#pragma warning disable CA1304, CA1311, CA1862 // ToLower() is what EF translates to the database's lower(); the comparison overloads do not translate.
            items = items.Where(e => e.Email.Contains(needle) || (e.DisplayName != null && e.DisplayName.ToLower().Contains(needle)));
#pragma warning restore CA1304, CA1311, CA1862
        }

        return items;
    }
}

/// <summary>Reads and writes the sightings of the report of the mapping through the application's context. Host-level: the table is not tenant-filtered.</summary>
public sealed class EfGroupSightingStore : IGroupSightingStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the scope that uses it.</summary>
    public EfGroupSightingStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public async Task<bool> UpsertAsync(IReadOnlyList<SightingUpdate> updates, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(updates);
        // One update per row: a batch may hold two for the same (kind, name), for example an external check answered once allowed and once denied. Two new rows with one key would
        // throw when the second is added, and the whole batch would be lost.
        var merged = updates
            .GroupBy(static u => (u.Kind, u.Name))
            .Select(static g => new SightingUpdate(g.Key.Kind, g.Key.Name, g.Sum(static u => u.Tokens), g.Any(static u => u.Seen)));
        foreach (var update in merged)
        {
            var row = await _context.Set<GroupSighting>().SingleOrDefaultAsync(e => e.Kind == update.Kind && e.Name == update.Name, cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                _context.Set<GroupSighting>().Add(new GroupSighting { Kind = update.Kind, Name = update.Name, Tokens = update.Tokens, LastSeenAt = update.Seen ? now : null, UpdatedAt = now });
                continue;
            }

            row.Tokens += update.Tokens;
            row.LastSeenAt = update.Seen ? now : row.LastSeenAt;
            row.UpdatedAt = now;
        }

        try
        {
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (IsDuplicateKey(exception))
        {
            // A parallel writer (another instance) added the same row first.
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GroupSighting>> ListAsync(CancellationToken cancellationToken)
        => await _context.Set<GroupSighting>().AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<DateTimeOffset> EnsureSinceAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var existing = await _context.Set<GroupSighting>().AsNoTracking().Where(e => e.Kind == GroupSightingKinds.Since).Select(static e => e.LastSeenAt).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (existing is { } known)
        {
            return known;
        }

        _context.Set<GroupSighting>().Add(new GroupSighting { Kind = GroupSightingKinds.Since, Name = string.Empty, LastSeenAt = now, UpdatedAt = now });
        try
        {
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return now;
        }
        catch (Exception exception) when (IsDuplicateKey(exception))
        {
            // A parallel first call (another instance, or the recorder of this one) wrote it: read what it recorded.
            _context.ChangeTracker.Clear();
            var recorded = await _context.Set<GroupSighting>().AsNoTracking().Where(e => e.Kind == GroupSightingKinds.Since).Select(static e => e.LastSeenAt).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (recorded.Count == 0)
            {
                // Nobody wrote it: this was not a lost race, so the original error stands.
                throw;
            }

            return recorded[0] ?? now;
        }
    }

    // Two writers adding the same key: a relational provider reports it as a DbUpdateException (a unique violation), the in-memory
    // provider of the tests as the ArgumentException of its dictionary ("An item with the same key has already been added."). Any
    // other ArgumentException is a different error and is not swallowed.
    private static bool IsDuplicateKey(Exception exception)
        => exception is DbUpdateException
            || (exception is ArgumentException && exception.Message.Contains("same key", StringComparison.OrdinalIgnoreCase));

    /// <inheritdoc />
    public async Task<int> PruneAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var stale = await _context.Set<GroupSighting>().Where(e => e.Kind != GroupSightingKinds.Since && e.UpdatedAt < cutoff).ToListAsync(cancellationToken).ConfigureAwait(false);
        _context.Set<GroupSighting>().RemoveRange(stale);
        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return stale.Count;
    }
}

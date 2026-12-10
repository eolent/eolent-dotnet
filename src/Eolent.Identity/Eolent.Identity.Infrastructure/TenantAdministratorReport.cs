using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Domain;
using Eolent.Kernel.Data;
using Eolent.Kernel.Tenants;
using Eolent.Tenants.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Identity.Infrastructure;

/// <summary>
/// Who holds the administrator role of each of some tenants, for the host operations of the tenants module. Each tenant is read inside its own tenant context, so the query filter stays on and a
/// page of tenants costs one query per tenant.
/// </summary>
public sealed class EfTenantAdministratorReport : ITenantAdministratorReport
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the report.</summary>
    /// <param name="context">The context of the request.</param>
    public EfTenantAdministratorReport(EolentDbContext context) => _context = context;

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Guid, TenantAdministratorState>> GetAsync(IReadOnlyCollection<Guid> tenantIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenantIds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(tenantIds.Count, ITenantLookup.MaxItems);
        var states = new Dictionary<Guid, TenantAdministratorState>();
        foreach (var tenantId in tenantIds.Distinct())
        {
            using var tenant = AmbientTenantContext.Use(tenantId);
            var holders = await (from role in _context.Set<Role>().AsNoTracking()
                                 join assignment in _context.Set<RoleAssignment>() on role.Id equals assignment.RoleId
                                 join principal in _context.Set<Principal>() on assignment.PrincipalId equals principal.Id
                                 where role.IsAdministrator && principal.Status != PrincipalStatus.Disabled
                                 select principal.Status).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
            states[tenantId] = holders.Contains(PrincipalStatus.Active) ? TenantAdministratorState.Active
                : holders.Count > 0 ? TenantAdministratorState.Invited
                : TenantAdministratorState.None;
        }

        return states;
    }
}

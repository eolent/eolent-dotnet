using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;

namespace Eolent.Identity.Application;

/// <summary>
/// The rule that a grantor gives only what they hold (spec/permissions.md section 2, ADR 0011), for the tenant roles of <see cref="IdentityService"/> and the host roles of <see cref="HostService"/>:
/// the current caller must hold every permission that is given, or the answer is <c>403 Eolent.PermissionNotHeld</c> with one item per permission it does not hold.
/// </summary>
internal static class GrantGuard
{
    /// <summary>
    /// Refuses unless the current caller holds every one of <paramref name="permissions"/>. The caller is the one of the request (<see cref="ICallerAccessor"/>): an agent holds what it was granted and the
    /// user it acts for holds, a host principal what its host grants say. Without a caller (a job, a handler) the guarded operations are refused, never exempted, whatever the list: the exempt paths
    /// (the first tenant administrator, `IdentityService.StageAdministratorInvitationAsync`; the development seed, `IdentityService.SeedAsync`; the bootstrap of the first host operator, `HostService.BootstrapAsync`) do not come through here.
    /// </summary>
    public static async Task RequireHeldAsync(IPermissionChecker checker, ICallerAccessor callers, IReadOnlyList<string> permissions, IReadOnlyList<string?>? pointers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(checker);
        ArgumentNullException.ThrowIfNull(callers);
        ArgumentNullException.ThrowIfNull(permissions);
        var caller = callers.Current ?? throw EolentException.Forbidden();
        if (permissions.Count == 0)
        {
            return;
        }

        var held = await checker.GetEffectivePermissionsAsync(caller, cancellationToken).ConfigureAwait(false);
        var missing = new List<string>();
        var missingPointers = new List<string?>();
        for (var i = 0; i < permissions.Count; i++)
        {
            if (!held.Contains(permissions[i]) && !missing.Contains(permissions[i], StringComparer.Ordinal))
            {
                missing.Add(permissions[i]);
                missingPointers.Add(pointers?[i]);
            }
        }

        if (missing.Count > 0)
        {
            throw new EolentPermissionNotHeldException(missing, missingPointers);
        }
    }
}

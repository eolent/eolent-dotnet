using System;
using Eolent.Kernel.Authorization;
using Microsoft.Extensions.Configuration;

namespace AppPrefix.Host;

/// <summary>
/// The grants of the host, built from the configuration: each user listed in <c>Administrators</c> (the <c>sub</c> of the token) is the administrator of the listed tenant and holds every tenant permission of
/// the installed modules, and each subject listed in <c>HostOperators</c> may manage tenants (the permissions of the tenants module). Each entry has <c>Subject</c> (the user id as a GUID: the kernel keys users by GUID,
/// so the token's <c>sub</c> must be one) and, for an administrator, <c>TenantId</c> (a GUID). A starting point; the roles and grants of the identity module replace it.
/// </summary>
internal static class ConfiguredGrants
{
    private static readonly string[] HostOperatorPermissions = ["Tenants.Tenants.Read", "Tenants.Tenants.Create", "Tenants.Tenants.Update", "Tenants.Tenants.Suspend", "Tenants.Tenants.Switch"];

    public static InMemoryGrantStore Build(IConfiguration configuration)
    {
        var store = new InMemoryGrantStore();
        foreach (var section in configuration.GetSection("Administrators").GetChildren())
        {
            store.Set(ReadGuid(section, "Subject"), ReadGuid(section, "TenantId"), true);
        }

        foreach (var section in configuration.GetSection("HostOperators").GetChildren())
        {
            store.Set(ReadGuid(section, "Subject"), null, false, HostOperatorPermissions);
        }

        return store;
    }

    internal static Guid ReadGuid(IConfigurationSection section, string key) =>
        Guid.TryParse(section[key], out var value)
            ? value
            : throw new InvalidOperationException($"{section.Path}:{key} must be a GUID (it is \"{section[key]}\").");

    internal static string ReadText(IConfigurationSection section, string key) =>
        string.IsNullOrWhiteSpace(section[key]) ? throw new InvalidOperationException($"{section.Path}:{key} is required.") : section[key]!;
}

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Tenants;
using Microsoft.Extensions.Configuration;

namespace AppPrefix.Host;

/// <summary>
/// The tenants of the host, read from the <c>Tenants</c> section of the configuration: a starting point until the tenants module provides the directory. Replace it with the module's directory
/// (<see cref="ITenantDirectory"/>) when you have one.
/// </summary>
internal sealed class ConfiguredTenantDirectory(IConfiguration configuration) : ITenantDirectory
{
    private readonly TenantInfo[] _tenants =
    [
        .. configuration.GetSection("Tenants").GetChildren().Select(static section => new TenantInfo(ConfiguredGrants.ReadGuid(section, "Id"), ConfiguredGrants.ReadText(section, "Slug"), TenantStatus.Active)),
    ];

    public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(_tenants.FirstOrDefault(t => t.Id == id));

    public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult(_tenants.FirstOrDefault(t => t.Slug == slug));
}

/// <summary>
/// The grants of the host, built from the <c>Administrators</c> section of the configuration: each listed user (the <c>sub</c> of the token) is the administrator of the listed tenant and holds every tenant
/// permission of the installed modules. Each entry has <c>Subject</c> (the user id as a GUID: the kernel keys users by GUID, so the token's <c>sub</c> must be one) and <c>TenantId</c> (a GUID). A starting point; the roles and grants of the identity module replace it.
/// </summary>
internal static class ConfiguredGrants
{
    public static InMemoryGrantStore Build(IConfiguration configuration)
    {
        var store = new InMemoryGrantStore();
        foreach (var section in configuration.GetSection("Administrators").GetChildren())
        {
            store.Set(ReadGuid(section, "Subject"), ReadGuid(section, "TenantId"), true);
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

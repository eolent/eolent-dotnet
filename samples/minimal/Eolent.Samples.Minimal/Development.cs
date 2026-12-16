using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Application;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Testing;
using Eolent.Tenants.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Samples.Minimal;

/// <summary>
/// Everything that makes the sample runnable without an identity provider and none of it fit for production: the two tenants of the conformance fixtures (created through the tenants module), the grants of the fixture
/// principals, and the test tokens, which are written to the file named by <c>EOLENT_SAMPLE_TOKENS_FILE</c> as <c>NAME=token</c> lines for a conformance run.
/// </summary>
internal static class Development
{
    /// <summary>The tenant of the group tests whose only administrator comes from the administrators' group.</summary>
    public static readonly Guid TenantGamma = Guid.Parse("d3e5f7a9-2b4c-4d6e-8f0a-1b2c3d4e5f60");

    /// <summary>A user of tenant A who holds the readers' role by hand: the readers' group calls for the same role, its seed role <c>seed:hand-member@alpha.example</c>.</summary>
    public static readonly TestPrincipal HandMember = new("hand member", Guid.Parse("0192f000-0000-7000-8000-0000000000a2"), ConformanceFixture.TenantA);

    /// <summary>
    /// Makes sure the two tenants of the conformance fixtures exist (alpha and beta, with the ids the fixtures name), through the same use case as the API. Call it after the schema exists. It is idempotent.
    /// </summary>
    public static async Task EnsureTenantsAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var provisioner = scope.ServiceProvider.GetRequiredService<TenantProvisioner>();
        await provisioner.EnsureAsync(ConformanceFixture.TenantA, "alpha", "Alpha", null, CancellationToken.None);
        await using var second = services.CreateAsyncScope();
        await second.ServiceProvider.GetRequiredService<TenantProvisioner>().EnsureAsync(ConformanceFixture.TenantB, "beta", "Beta", null, CancellationToken.None);
        await using var third = services.CreateAsyncScope();
        await third.ServiceProvider.GetRequiredService<TenantProvisioner>().EnsureAsync(TenantGamma, "gamma", "Gamma", null, CancellationToken.None);
    }

    /// <summary>
    /// What each fixture principal may do (spec/permissions.md): the users of the tenants hold the widgets and the audit log, the limited user nothing, the agent only reads widgets. The tenant principals are registered
    /// in the identity module by its development seed (<see cref="IdentitySettings"/>); a host principal is not registered there, so its grants stay here: it may switch tenants only when its name says so.
    /// </summary>
    public static InMemoryGrantStore HostGrants(bool bench)
    {
        var store = new InMemoryGrantStore();
        string[] switching = ["Tenants.Tenants", "Tenants.Tenants.Switch", "Widgets.Widgets", "Widgets.Widgets.Read", "Audit.AuditLogs", "Audit.AuditLogs.Read"];

        // The bench: what the tenants screens of the kit need, as the ERP sample's host operator holds it.
        if (bench)
        {
            switching = [.. switching, "Tenants.Tenants.Read", "Tenants.Tenants.Create", "Tenants.Tenants.Update", "Tenants.Tenants.Suspend", "Identity.TenantAdministrators", "Identity.TenantAdministrators.Invite"];
        }

        store.Set(ConformanceFixture.HostSwitch.Subject, null, false, switching);
        store.Set(ConformanceFixture.Host.Subject, null, false, "Jobs.HostRuns.Read", "Widgets.HostJobs.Run", "Settings.HostSettings.Read", "Settings.HostSettings.Manage", "Webhooks.HostSubscriptions.Manage", "Tenants.Tenants.Read", "Identity.GroupMapping.Read");
        return store;
    }

    /// <summary>The largest file of the conformance run (<c>EOLENT_FILES_MAX_BYTES</c>, the <c>maxBytes</c> of the fixtures): the suite sends a file of exactly that size and one byte more.</summary>
    public static async Task SeedFileLimitAsync(IServiceProvider services, IConfiguration configuration)
    {
        if (long.TryParse(configuration["EOLENT_FILES_MAX_BYTES"], System.Globalization.CultureInfo.InvariantCulture, out var limit))
        {
            await using var scope = services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ISettings>().SetAsync(FileSettings.MaxBytes, SettingLevel.Global, limit);
        }
    }

    /// <summary>The grants of the host: tenant principals from the identity module (its own grants, or the external source's), the host principal of the fixtures from memory.</summary>
    internal sealed class FixtureGrants(IGrantStore tenants, InMemoryGrantStore host) : IGrantStore
    {
        public Task<Grants> GetGrantsAsync(Guid principalId, Guid? tenantId, CancellationToken cancellationToken)
            => tenantId is null ? host.GetGrantsAsync(principalId, tenantId, cancellationToken) : tenants.GetGrantsAsync(principalId, tenantId, cancellationToken);
    }

    /// <summary>
    /// The settings of the identity module for this host: the test token issuer passes as it is (its <c>sub</c> is the principal id) and the fixture principals of the tenants are seeded. For the suite's
    /// "groups" category the people of the sample's test identity provider (<see cref="ProviderTokens"/>) are auto-provisioned, and the suite's groups are mapped to the hand member's seed role and to the
    /// tenant administrator. With <paramref name="permissionService"/> (the external grants run, <c>EOLENT_SAMPLE_PERMISSION_SERVICE</c>) the grants come from the hub's conformance permission service at that
    /// address, and tenant A's user is the tenant administrator: administrators stay the identity module's, so it may call the role operations the suite expects 409 from.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> IdentitySettings(string? permissionService, bool bench)
    {
        var external = !string.IsNullOrEmpty(permissionService);
        string[] everything = ["Widgets.Widgets", "Widgets.Widgets.Read", "Widgets.Widgets.Create", "Widgets.Widgets.Update", "Identity.Users.Invite", "Audit.AuditLogs", "Audit.AuditLogs.Read", "Jobs.Runs.Read", "Jobs.Calendars.Manage", "Jobs.Schedules.Manage", "Widgets.Jobs.Run", "Settings.Settings", "Settings.Settings.Read", "Settings.Settings.Manage", "Webhooks.Subscriptions", "Webhooks.Subscriptions.Manage"];
        var settings = new Dictionary<string, string?>(IdentitySeedSettings.Build(
            // On the bench the users of the tenants are administrators: they hold the users, roles and gadgets screens too.
            (ConformanceFixture.UserA, "user@alpha.example", external || bench, everything),
            (ConformanceFixture.UserB, "user@beta.example", bench, everything),
            (ConformanceFixture.UserALimited, "limited@alpha.example", false, []),
            (ConformanceFixture.AgentA, "agent@alpha.example", false, ["Widgets.Widgets.Read"]),
            (HandMember, "hand-member@alpha.example", false, ["Widgets.Widgets.Read"])), StringComparer.Ordinal)
        {
            ["Identity:AutoProvision"] = "true",
            ["Identity:GroupRoles:TenantRoles:conformance-readers"] = "seed:hand-member@alpha.example",
            ["Identity:GroupRoles:TenantRoles:conformance-admins"] = "@administrator",
        };
        if (external)
        {
            settings["Identity:ExternalGrants:CheckUri"] = permissionService!.TrimEnd('/') + "/check?subject={subject}&tenant={tenant}&resource={resource}&verb={verb}";
            settings["Identity:ExternalGrants:Mapping:0:Resource"] = "widgets";
            settings["Identity:ExternalGrants:Mapping:0:Verb"] = "create";
            settings["Identity:ExternalGrants:Mapping:0:Grants:0"] = "Widgets.Widgets.Create";
        }

        return settings;
    }

    /// <summary>
    /// Writes the tokens of the fixture principals as <c>NAME=token</c> lines when the environment asks for it, and <c>EOLENT_TOKEN_EXTERNAL</c>, the person of the external grants run, whose grants come from the
    /// permission service (an hour, no groups).
    /// </summary>
    public static void WriteTokens(TestTokenIssuer issuer, ProviderTokens provider)
    {
        var path = Environment.GetEnvironmentVariable("EOLENT_SAMPLE_TOKENS_FILE");
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        var external = provider.Issue(ProviderTokens.ExternalMember, ConformanceFixture.TenantA, null, TimeSpan.FromHours(1));
        File.WriteAllLines(path, issuer.ConformanceTokens().Select(static pair => $"{pair.Key}={pair.Value}").Append("EOLENT_TOKEN_EXTERNAL=" + external));
    }
}

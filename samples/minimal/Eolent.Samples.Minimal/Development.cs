using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Testing;
using Eolent.Tenants.Application;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Samples.Minimal;

/// <summary>
/// Everything that makes the sample runnable without an identity provider and none of it fit for production: the two tenants of the conformance fixtures (created through the tenants module), the grants of the fixture
/// principals, and the test tokens, which are written to the file named by <c>EOLENT_SAMPLE_TOKENS_FILE</c> as <c>NAME=token</c> lines for a conformance run.
/// </summary>
internal static class Development
{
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
    }

    /// <summary>
    /// What each fixture principal may do (spec/permissions.md): the users of the tenants hold the widgets and the audit log, the limited user nothing, the agent only reads widgets. The tenant principals are registered
    /// in the identity module by its development seed (<see cref="IdentitySettings"/>); a host principal is not registered there, so its grants stay here: it may switch tenants only when its name says so.
    /// </summary>
    public static InMemoryGrantStore HostGrants()
    {
        var store = new InMemoryGrantStore();
        store.Set(ConformanceFixture.HostSwitch.Subject, null, false, "Tenants.Tenants", "Tenants.Tenants.Switch", "Widgets.Widgets", "Widgets.Widgets.Read", "Audit.AuditLogs", "Audit.AuditLogs.Read");
        store.Set(ConformanceFixture.Host.Subject, null, false, "Jobs.HostRuns.Read", "Widgets.HostJobs.Run");
        return store;
    }

    /// <summary>The grants of the host: tenant principals from the identity module, the host principal of the fixtures from memory.</summary>
    internal sealed class FixtureGrants(IdentityGrantStore tenants, InMemoryGrantStore host) : IGrantStore
    {
        public Task<Grants> GetGrantsAsync(Guid principalId, Guid? tenantId, CancellationToken cancellationToken)
            => tenantId is null ? host.GetGrantsAsync(principalId, tenantId, cancellationToken) : tenants.GetGrantsAsync(principalId, tenantId, cancellationToken);
    }

    /// <summary>The settings of the identity module for this host: the test token issuer passes as it is (its <c>sub</c> is the principal id) and the fixture principals of the tenants are seeded.</summary>
    public static IReadOnlyDictionary<string, string?> IdentitySettings()
    {
        string[] everything = ["Widgets.Widgets", "Widgets.Widgets.Read", "Widgets.Widgets.Create", "Widgets.Widgets.Update", "Audit.AuditLogs", "Audit.AuditLogs.Read", "Jobs.Runs.Read", "Jobs.Calendars.Manage", "Jobs.Schedules.Manage", "Widgets.Jobs.Run"];
        return IdentitySeedSettings.Build(
            (ConformanceFixture.UserA, "user@alpha.example", false, everything),
            (ConformanceFixture.UserB, "user@beta.example", false, everything),
            (ConformanceFixture.UserALimited, "limited@alpha.example", false, []),
            (ConformanceFixture.AgentA, "agent@alpha.example", false, ["Widgets.Widgets.Read"]));
    }

    /// <summary>Writes the tokens of the fixture principals as <c>NAME=token</c> lines when the environment asks for it.</summary>
    public static void WriteTokens(TestTokenIssuer issuer)
    {
        var path = Environment.GetEnvironmentVariable("EOLENT_SAMPLE_TOKENS_FILE");
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        File.WriteAllLines(path, issuer.ConformanceTokens().Select(static pair => $"{pair.Key}={pair.Value}"));
    }
}

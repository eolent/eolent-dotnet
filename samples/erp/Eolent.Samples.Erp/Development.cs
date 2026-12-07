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

namespace Eolent.Samples.Erp;

/// <summary>
/// Everything that makes the host runnable without an identity provider and none of it fit for production: the two tenants of the conformance fixtures (created through the tenants module), the grants of the fixture principals
/// (the host operator's in memory) and the test tokens, which are written to the file named by <c>EOLENT_SAMPLE_TOKENS_FILE</c> as <c>NAME=token</c> lines.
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
    /// The grants of the host operator of the fixtures (<see cref="ConformanceFixture.HostSwitch"/>, token <c>EOLENT_TOKEN_HOST_SWITCH</c>): every permission of the tenants screens and the invitation of a tenant's
    /// administrator, plus switching tenants, which <c>GET /api/v1/me/access</c> needs: it is tenant-scoped, so a host principal reads its access by naming a tenant in <c>X-Eolent-Tenant</c> (spec/permissions.md section 4).
    /// It is not registered in the identity module (the test token's subject is not bound to an operator there), so its grants stay here. The other host principal of the fixtures holds nothing.
    /// </summary>
    public static InMemoryGrantStore HostGrants()
    {
        var store = new InMemoryGrantStore();
        store.Set(
            ConformanceFixture.HostSwitch.Subject,
            null,
            false,
            "Tenants.Tenants",
            "Tenants.Tenants.Read",
            "Tenants.Tenants.Create",
            "Tenants.Tenants.Update",
            "Tenants.Tenants.Suspend",
            "Tenants.Tenants.Switch",
            "Identity.TenantAdministrators",
            "Identity.TenantAdministrators.Invite");
        return store;
    }

    /// <summary>The grants of the host: tenant principals from the identity module, the host operator of the fixtures from memory.</summary>
    internal sealed class FixtureGrants(IdentityGrantStore tenants, InMemoryGrantStore host) : IGrantStore
    {
        public Task<Grants> GetGrantsAsync(Guid principalId, Guid? tenantId, CancellationToken cancellationToken)
            => tenantId is null ? host.GetGrantsAsync(principalId, tenantId, cancellationToken) : tenants.GetGrantsAsync(principalId, tenantId, cancellationToken);
    }

    /// <summary>
    /// The settings of the identity module for this host: the test token issuer passes as it is (its <c>sub</c> is the principal id) and the fixture principals of the tenants are seeded. The user of tenant A administers
    /// it (every permission of the modules), the limited user of tenant A only reads invoices and the catalog, the user of tenant B administers the other tenant. The host principals are not seeded (see <see cref="HostGrants"/>).
    /// </summary>
    public static IReadOnlyDictionary<string, string?> IdentitySettings() => IdentitySeedSettings.Build(
        (ConformanceFixture.UserA, "user@alpha.example", true, []),
        (ConformanceFixture.UserB, "user@beta.example", true, []),
        (ConformanceFixture.UserALimited, "limited@alpha.example", false, ["Invoicing.Invoices", "Invoicing.Invoices.Read", "Invoicing.Catalog", "Invoicing.Catalog.Read", "Parties.Companies", "Parties.Companies.Read"]));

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

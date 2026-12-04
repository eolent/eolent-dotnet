using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Testing;
using Eolent.Tenants.Application;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Samples.Erp;

/// <summary>
/// Everything that makes the host runnable without an identity provider and none of it fit for production: the two tenants of the conformance fixtures (created through the tenants module), the grants of the fixture principals
/// and the test tokens, which are written to the file named by <c>EOLENT_SAMPLE_TOKENS_FILE</c> as <c>NAME=token</c> lines.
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
    /// The settings of the identity module for this host: the test token issuer passes as it is (its <c>sub</c> is the principal id) and the fixture principals are seeded. The user of tenant A administers it (every
    /// permission of the modules), the limited user of tenant A only reads invoices and the catalog, the user of tenant B administers the other tenant, and the host principal is registered nowhere and so holds nothing.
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

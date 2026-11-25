using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;

namespace Eolent.Samples.Erp;

/// <summary>
/// Everything that makes the host runnable without an identity provider or a tenants module, and none of it fit for production: the two tenants of the conformance fixtures, the grants of the fixture principals
/// and the test tokens, which are written to the file named by <c>EOLENT_SAMPLE_TOKENS_FILE</c> as <c>NAME=token</c> lines.
/// </summary>
internal static class Development
{
    /// <summary>The tenants of the conformance fixtures.</summary>
    internal sealed class FixtureTenants : ITenantDirectory
    {
        private static readonly TenantInfo[] Tenants =
        [
            new(ConformanceFixture.TenantA, "alpha", TenantStatus.Active),
            new(ConformanceFixture.TenantB, "beta", TenantStatus.Active),
        ];

        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Tenants.FirstOrDefault(t => t.Id == id));

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult(Tenants.FirstOrDefault(t => t.Slug == slug));
    }

    /// <summary>
    /// What each fixture principal may do: the user of tenant A administers it (every permission of the modules), the limited user of tenant A only reads invoices and the catalog, the user of tenant B administers
    /// the other tenant, and a host principal acts in no tenant.
    /// </summary>
    public static InMemoryGrantStore Grants()
    {
        var store = new InMemoryGrantStore();
        store.Set(ConformanceFixture.UserA.Subject, ConformanceFixture.TenantA, true);
        store.Set(ConformanceFixture.UserB.Subject, ConformanceFixture.TenantB, true);
        store.Set(ConformanceFixture.UserALimited.Subject, ConformanceFixture.TenantA, false, "Invoicing.Invoices", "Invoicing.Invoices.Read", "Invoicing.Catalog", "Invoicing.Catalog.Read", "Parties.Companies", "Parties.Companies.Read");
        store.Set(ConformanceFixture.Host.Subject, null, false);
        return store;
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

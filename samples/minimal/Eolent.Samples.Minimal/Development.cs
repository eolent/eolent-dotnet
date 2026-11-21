using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;

namespace Eolent.Samples.Minimal;

/// <summary>
/// Everything that makes the sample runnable without an identity provider or a tenants module, and none of it fit for production: the two tenants of the conformance fixtures, the grants of the fixture
/// principals, and the test tokens, which are written to the file named by <c>EOLENT_SAMPLE_TOKENS_FILE</c> as <c>NAME=token</c> lines for a conformance run.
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

    /// <summary>What each fixture principal may do (spec/permissions.md): the users of the tenants hold the widgets and the audit log, the limited user nothing, a host principal may switch tenants only when its name says so.</summary>
    public static InMemoryGrantStore Grants()
    {
        var store = new InMemoryGrantStore();
        string[] everything = ["Widgets.Widgets", "Widgets.Widgets.Read", "Widgets.Widgets.Create", "Widgets.Widgets.Update", "Audit.AuditLogs", "Audit.AuditLogs.Read"];
        store.Set(ConformanceFixture.UserA.Subject, ConformanceFixture.TenantA, false, everything);
        store.Set(ConformanceFixture.UserB.Subject, ConformanceFixture.TenantB, false, everything);
        store.Set(ConformanceFixture.UserALimited.Subject, ConformanceFixture.TenantA, false);
        store.Set(ConformanceFixture.HostSwitch.Subject, null, false, "Tenants.Tenants", "Tenants.Tenants.Switch", "Widgets.Widgets", "Widgets.Widgets.Read", "Audit.AuditLogs", "Audit.AuditLogs.Read");
        store.Set(ConformanceFixture.AgentA.Subject, ConformanceFixture.TenantA, false, "Widgets.Widgets.Read");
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

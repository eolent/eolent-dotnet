using System;
using System.Collections.Generic;
using System.Globalization;

namespace Eolent.Kernel.Testing;

/// <summary>
/// The configuration of the identity module for a sample or test host that uses the test token issuer: the issuer passes as it is (its <c>sub</c> is the Eolent principal id), and the principals of the conformance
/// fixtures are registered by the module's development seed, so their grants are real roles of the identity module. FOR DEVELOPMENT ONLY: a Production host refuses to start with it.
/// </summary>
public static class IdentitySeedSettings
{
    /// <summary>Settings (configuration keys and values) that trust the test issuer and seed the given principals: the fixture principal, its address, whether it administers its tenant, and the permissions of its own role.</summary>
    public static IReadOnlyDictionary<string, string?> Build(params (TestPrincipal Principal, string Email, bool Administrator, IReadOnlyCollection<string> Permissions)[] principals)
    {
        ArgumentNullException.ThrowIfNull(principals);
        var settings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Identity:Issuers:0:Issuer"] = TestTokenIssuer.Issuer,
            ["Identity:Issuers:0:SubjectIsPrincipalId"] = "true",
            ["Identity:Seed:Enabled"] = "true",
        };
        for (var i = 0; i < principals.Length; i++)
        {
            var (principal, email, administrator, permissions) = principals[i];
            var prefix = "Identity:Seed:Principals:" + i.ToString(CultureInfo.InvariantCulture) + ":";
            settings[prefix + "TenantId"] = (principal.TenantId ?? throw new ArgumentException("A seeded principal belongs to a tenant.", nameof(principals))).ToString();
            settings[prefix + "PrincipalId"] = principal.Subject.ToString();
            settings[prefix + "Email"] = email;
            settings[prefix + "Administrator"] = administrator ? "true" : "false";
            var j = 0;
            foreach (var permission in permissions)
            {
                settings[prefix + "Permissions:" + (j++).ToString(CultureInfo.InvariantCulture)] = permission;
            }
        }

        return settings;
    }
}

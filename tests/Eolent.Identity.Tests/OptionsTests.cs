using System;
using System.Threading.Tasks;
using Eolent.Identity.Application;

namespace Eolent.Identity.Tests;

/// <summary>The settings of the module and the guard that keeps test-only settings out of Production.</summary>
public sealed class OptionsTests
{
    private static IdentityOptions Seeded(bool issuers = false)
    {
        var options = new IdentityOptions();
        options.Seed.Enabled = true;
        options.Seed.Principals.Add(new SeedPrincipal { TenantId = Guid.NewGuid(), PrincipalId = Guid.NewGuid(), Email = "a@b.example" });
        if (issuers)
        {
            options.Issuers.Add(new IssuerOptions { Issuer = "https://test" });
        }

        return options;
    }

    [Fact]
    public void The_seed_and_the_subject_is_principal_issuers_are_fine_in_development_and_refused_in_production()
    {
        Assert.Empty(Seeded(issuers: true).Problems(isProduction: false));
        var problems = Seeded(issuers: true).Problems(isProduction: true);
        Assert.Equal(2, problems.Count);
        Assert.Contains(problems, static p => p.Contains("Identity:Seed", StringComparison.Ordinal));
        Assert.Contains(problems, static p => p.Contains("Identity:Issuers", StringComparison.Ordinal));
        Assert.Empty(new IdentityOptions().Problems(isProduction: true));
    }

    [Fact]
    public void A_seed_principal_without_its_ids_or_address_and_an_issuer_without_its_name_are_problems()
    {
        var options = new IdentityOptions();
        options.Seed.Principals.Add(new SeedPrincipal());
        options.Issuers.Add(new IssuerOptions());
        Assert.Equal(2, options.Problems(isProduction: false).Count);
    }

    [Fact]
    public void The_same_bootstrap_operator_listed_twice_is_a_problem_in_every_environment()
    {
        var options = new IdentityOptions();
        options.Bootstrap.HostOperators.Add(new BootstrapOperator { Issuer = "https://idp", Subject = "a" });
        options.Bootstrap.HostOperators.Add(new BootstrapOperator { Issuer = " https://idp", Subject = "a " });
        options.Bootstrap.HostOperators.Add(new BootstrapOperator { Issuer = "https://idp", Subject = "b" });
        Assert.Contains("listed more than once", Assert.Single(options.Problems(isProduction: true)), StringComparison.Ordinal);
    }

    [Fact]
    public void An_operator_entry_with_nothing_in_it_is_no_operator_and_no_problem()
    {
        // What a compose file produces when the first host operator is not set up yet: the keys are there, empty.
        var options = new IdentityOptions();
        options.Bootstrap.HostOperators.Add(new BootstrapOperator { Issuer = string.Empty, Subject = " ", DisplayName = string.Empty });

        Assert.Empty(options.Bootstrap.ConfiguredOperators());
        Assert.Empty(options.Problems(isProduction: true));
    }

    [Fact]
    public void An_operator_entry_that_is_half_filled_in_is_still_a_problem_and_a_filled_one_is_configured()
    {
        var options = new IdentityOptions();
        options.Bootstrap.HostOperators.Add(new BootstrapOperator { Issuer = "https://idp", Subject = string.Empty });
        options.Bootstrap.HostOperators.Add(new BootstrapOperator { Issuer = "https://idp", Subject = "a" });
        options.Bootstrap.HostOperators.Add(new BootstrapOperator());

        Assert.Equal(2, options.Bootstrap.ConfiguredOperators().Count);
        Assert.Contains("every operator needs Issuer and Subject", Assert.Single(options.Problems(isProduction: true)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_in_production_with_the_seed_enabled_does_not_start()
    {
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Task.Run(() => new IdentityHost(configure: null, environment: "Production")));
        Assert.Contains("Identity:Seed", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_in_production_with_a_subject_is_principal_issuer_does_not_start()
    {
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Task.Run(() => new IdentityHost(static settings =>
        {
            settings["Identity:Seed:Enabled"] = "false";
            settings["Identity:Issuers:0:Issuer"] = "https://test";
        }, "Production")));
        Assert.Contains("Identity:Issuers", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_seed_that_grants_a_host_permission_or_an_unknown_one_stops_the_startup()
    {
        foreach (var permission in new[] { "Tenants.Tenants.Switch", "No.Such.Permission" })
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Task.Run(() => new IdentityHost(settings =>
            {
                settings["Identity:Seed:Principals:1:Permissions:2"] = permission;
            })));
            Assert.Contains(permission, failure.Message, StringComparison.Ordinal);
        }
    }
}

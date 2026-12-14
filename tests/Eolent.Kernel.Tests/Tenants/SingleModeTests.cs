using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Tests.Tenants;

/// <summary>The single mode of spec/tenancy.md section 2a (hub ADR 0017): one built-in tenant, no resolution, no host principals.</summary>
public sealed class SingleModeTests
{
    private static readonly Guid BuiltIn = Guid.Parse("5e1f0f7e-3b0e-4b8c-8f6f-1a2d6f7c9e10");
    private static readonly Guid Other = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    private static TenancyOptions Single() => new() { Mode = TenancyMode.SingleTenant, BuiltInTenantId = BuiltIn, BuiltInTenantName = "Acme" };

    /// <summary>A directory that must never be asked: a single deployment resolves nothing.</summary>
    private sealed class NoLookups : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => throw new InvalidOperationException("looked up");

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => throw new InvalidOperationException("looked up");
    }

    private static Task<TenantResolution> Resolve(TenantSignals signals, Tenancy operation = Tenancy.TenantScoped)
        => TenantResolver.ResolveAsync(signals, operation, new NoLookups(), Single(), _ => throw new InvalidOperationException("asked to switch"), CancellationToken.None);

    private static TenantSignals Signals(bool authenticated, Guid? claim = null, string? header = null, string? host = null)
        => new(authenticated, claim, header, host, TenancyMode.SingleTenant);

    [Fact]
    public async Task A_token_without_tenant_id_acts_in_the_built_in_tenant()
    {
        var result = await Resolve(Signals(true));

        Assert.True(result.Succeeded);
        Assert.Equal(BuiltIn, result.Tenant?.Id);
        Assert.Equal("Acme", result.Tenant?.Name);
        Assert.Equal(TenantStatus.Active, result.Tenant?.Status);
    }

    [Fact]
    public async Task A_token_with_the_built_in_tenant_acts_in_it_and_one_naming_another_tenant_is_unauthenticated()
    {
        Assert.Equal(BuiltIn, (await Resolve(Signals(true, BuiltIn))).Tenant?.Id);

        var other = await Resolve(Signals(true, Other));
        Assert.Equal((401, "Eolent.Unauthenticated"), (other.Error?.Status, other.Error?.Code));
    }

    [Theory]
    [InlineData("bbbbbbbb-0000-4000-8000-000000000002")]
    [InlineData("not-a-tenant-id")]
    [InlineData("")]
    public async Task The_tenant_header_is_ignored_whatever_it_says(string header)
    {
        var result = await Resolve(Signals(true, header: header));

        Assert.True(result.Succeeded);
        Assert.Equal(BuiltIn, result.Tenant?.Id);
    }

    [Fact]
    public async Task The_host_name_is_ignored()
    {
        var options = Single();
        var result = await TenantResolver.ResolveAsync(Signals(false, host: "globex.example.com"), Tenancy.TenantScoped, new NoLookups(), options, _ => Task.FromResult(false), CancellationToken.None);

        Assert.Equal(BuiltIn, result.Tenant?.Id);
    }

    [Fact]
    public async Task An_unauthenticated_request_runs_in_the_built_in_tenant_and_a_none_operation_gets_no_tenant()
    {
        Assert.Equal(BuiltIn, (await Resolve(Signals(false))).Tenant?.Id);

        var none = await Resolve(Signals(true), Tenancy.None);
        Assert.True(none.Succeeded);
        Assert.Null(none.Tenant);
    }

    [Fact]
    public void A_single_deployment_has_no_host_principals()
    {
        var withoutClaim = Signals(true);

        Assert.False(withoutClaim.IsHostPrincipal);
        Assert.True(withoutClaim.IsTenantPrincipal);
        Assert.False(Signals(false).IsTenantPrincipal);

        // The same token in a multi deployment is a host principal's.
        Assert.True(new TenantSignals(true, null, null, null).IsHostPrincipal);
    }

    [Fact]
    public void Settings_that_do_not_fit_together_stop_the_application()
    {
        static string Fails(Action<TenancyOptions> configure)
            => Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddEolentTenancy(configure)).Message;

        Assert.Contains("BuiltInTenantId", Fails(o => o.Mode = TenancyMode.SingleTenant), StringComparison.Ordinal);
        Assert.Contains("nil UUID", Fails(o => { o.Mode = TenancyMode.SingleTenant; o.BuiltInTenantId = Guid.Empty; }), StringComparison.Ordinal);
        Assert.Contains("BaseDomain", Fails(o => { o.Mode = TenancyMode.SingleTenant; o.BuiltInTenantId = BuiltIn; o.BaseDomain = "example.com"; }), StringComparison.Ordinal);
        Assert.Contains("set Mode to Single", Fails(o => o.BuiltInTenantId = BuiltIn), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_single_deployment_gets_the_built_in_directory_and_the_mode()
    {
        var services = new ServiceCollection().AddEolentTenancy(o => { o.Mode = TenancyMode.SingleTenant; o.BuiltInTenantId = BuiltIn; });
        using var provider = services.BuildServiceProvider();

        var directory = provider.GetRequiredService<ITenantDirectory>();
        Assert.IsType<BuiltInTenantDirectory>(directory);
        Assert.Equal(TenantStatus.Active, (await directory.FindByIdAsync(BuiltIn, CancellationToken.None))?.Status);
        Assert.Equal(BuiltIn, (await directory.FindBySlugAsync(TenancyOptions.BuiltInTenantSlug, CancellationToken.None))?.Id);
        Assert.Null(await directory.FindByIdAsync(Other, CancellationToken.None));

        var mode = provider.GetRequiredService<ITenancyMode>();
        Assert.Equal((TenancyMode.SingleTenant, BuiltIn), (mode.Mode, mode.BuiltInTenantId));
    }

    [Fact]
    public void A_multi_deployment_is_the_default_and_gets_no_directory()
    {
        using var provider = new ServiceCollection().AddEolentTenancy().BuildServiceProvider();

        Assert.Equal(TenancyMode.MultiTenant, provider.GetRequiredService<ITenancyMode>().Mode);
        Assert.Null(provider.GetService<ITenantDirectory>());
    }

    [Fact]
    public void The_settings_are_read_from_configuration_with_the_contracts_names()
    {
        var section = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Eolent:Tenancy:Mode"] = "single",
            ["Eolent:Tenancy:BuiltInTenantId"] = BuiltIn.ToString(),
            ["Eolent:Tenancy:BuiltInTenantName"] = "Acme",
        }).Build().GetSection("Eolent:Tenancy");

        using var provider = new ServiceCollection().AddEolentTenancy(section).BuildServiceProvider();
        var options = provider.GetRequiredService<TenancyOptions>();

        Assert.Equal((TenancyMode.SingleTenant, BuiltIn, "Acme"), (options.Mode, options.BuiltInTenantId, options.BuiltInTenantName));
    }

    [Theory]
    [InlineData("Single")]
    [InlineData("Multi")]
    public void The_removed_fixed_tenant_key_stops_the_application_and_names_the_single_mode(string mode)
    {
        var section = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Eolent:Tenancy:Mode"] = mode,
            ["Eolent:Tenancy:FixedTenantId"] = BuiltIn.ToString(),
        }).Build().GetSection("Eolent:Tenancy");

        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddEolentTenancy(section));

        Assert.Contains("FixedTenantId was removed", error.Message, StringComparison.Ordinal);
        Assert.Contains("Mode to Single", error.Message, StringComparison.Ordinal);
        Assert.Contains("Eolent:Tenancy:BuiltInTenantId", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Mode", "both", "Single or Multi")]
    [InlineData("BuiltInTenantId", "abc", "must be a UUID")]
    public void A_wrong_configuration_value_names_its_key(string key, string value, string message)
    {
        var section = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();

        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddEolentTenancy(section));
        Assert.Contains("Eolent:Tenancy:" + key, error.Message, StringComparison.Ordinal);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("single", TenancyMode.SingleTenant)]
    [InlineData("SINGLE", TenancyMode.SingleTenant)]
    [InlineData("Multi", TenancyMode.MultiTenant)]
    public void The_contracts_names_of_the_modes(string text, TenancyMode mode)
    {
        Assert.True(TenancyModes.TryParse(text, out var parsed));
        Assert.Equal(mode, parsed);
        Assert.Equal(text.ToLowerInvariant(), TenancyModes.Name(parsed));
    }

    [Theory]
    [InlineData("SingleTenant")]
    [InlineData("MultiTenant")]
    [InlineData("both")]
    public void Only_the_contracts_names_are_read(string text)
    {
        Assert.False(TenancyModes.TryParse(text, out _));
    }
}

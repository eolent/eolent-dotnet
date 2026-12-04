using System;
using System.IO;

namespace Eolent.ReferenceIdp.Claims.Tests;

public sealed class TenantBindingsTests : IDisposable
{
    private static readonly Guid TenantA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TenantB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private readonly string _folder = Directory.CreateTempSubdirectory("bindings").FullName;

    private string File => Path.Combine(_folder, "bindings.json");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void The_first_organisation_of_a_tenant_is_bound_and_stays_bound()
    {
        var bindings = new TenantBindings(File);
        Assert.Equal(BindingOutcome.Bound, bindings.Bind("1", TenantA));
        Assert.Equal(BindingOutcome.Bound, bindings.Bind("1", TenantA));
    }

    [Fact]
    public void Two_organisations_get_their_own_tenants()
    {
        var bindings = new TenantBindings(File);
        Assert.Equal(BindingOutcome.Bound, bindings.Bind("1", TenantA));
        Assert.Equal(BindingOutcome.Bound, bindings.Bind("2", TenantB));
    }

    [Fact]
    public void A_second_organisation_claiming_a_bound_tenant_is_a_conflict()
    {
        var bindings = new TenantBindings(File);
        bindings.Bind("1", TenantA);
        Assert.Equal(BindingOutcome.Conflict, bindings.Bind("2", TenantA));
    }

    [Fact]
    public void A_changed_tenant_of_a_bound_organisation_is_a_conflict()
    {
        var bindings = new TenantBindings(File);
        bindings.Bind("1", TenantA);
        Assert.Equal(BindingOutcome.Conflict, bindings.Bind("1", TenantB));
    }

    [Fact]
    public void Correcting_the_first_organisation_never_binds_the_one_that_conflicted()
    {
        // The bug of the spike: the conflicting organisation was written to the map, so a later correction of the first one silently re-bound the second.
        var bindings = new TenantBindings(File);
        bindings.Bind("1", TenantA);
        Assert.Equal(BindingOutcome.Conflict, bindings.Bind("2", TenantA));
        Assert.Equal(BindingOutcome.Conflict, bindings.Bind("1", TenantB));
        Assert.Equal(BindingOutcome.Conflict, bindings.Bind("2", TenantA));
        Assert.Equal(BindingOutcome.Bound, bindings.Bind("1", TenantA));
    }

    [Fact]
    public void A_restart_keeps_the_bindings()
    {
        new TenantBindings(File).Bind("1", TenantA);
        var restarted = new TenantBindings(File);
        Assert.Equal(BindingOutcome.Conflict, restarted.Bind("2", TenantA));
        Assert.Equal(BindingOutcome.Bound, restarted.Bind("1", TenantA));
    }

    [Fact]
    public void Deleting_a_binding_by_hand_takes_effect_without_a_restart()
    {
        var bindings = new TenantBindings(File);
        bindings.Bind("1", TenantA);
        Assert.Equal(BindingOutcome.Conflict, bindings.Bind("2", TenantA));

        System.IO.File.WriteAllText(File, "{\"Organisations\":{}}");
        System.IO.File.SetLastWriteTimeUtc(File, DateTime.UtcNow.AddMinutes(1));

        Assert.Equal(BindingOutcome.Bound, bindings.Bind("2", TenantA));
    }
}

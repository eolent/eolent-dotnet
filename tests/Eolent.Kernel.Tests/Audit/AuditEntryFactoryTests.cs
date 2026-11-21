using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Events;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Tests.Audit;

public sealed class AuditEntryFactoryTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid Other = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static readonly Guid Jana = Guid.Parse("11111111-0000-4000-8000-000000000001");

    private static ServiceProvider Host()
        => TestHost.Build(
            services =>
            {
                services.AddSingleton(new AuditOptions());
                services.AddScoped<AuditEntryFactory>();
            },
            Samples.Json("tenants"),
            Samples.Json("identity"),
            Samples.Json("audit"));

    [Fact]
    public void An_entry_for_a_tenant_needs_the_same_tenant_in_the_event_context()
    {
        using var host = Host();
        using var scope = host.CreateScope();
        var factory = scope.ServiceProvider.GetRequiredService<AuditEntryFactory>();

        using (AmbientEventContext.Use(new EventContext(null, ActorType.User, Jana)))
        {
            Assert.Throws<InvalidOperationException>(() => factory.CreateChange(AuditKind.Create, "Identity.User", "1", Tenant, []));
        }

        using (AmbientEventContext.Use(new EventContext(Other, ActorType.User, Jana)))
        {
            Assert.Throws<InvalidOperationException>(() => factory.CreateChange(AuditKind.Create, "Identity.User", "1", Tenant, []));
        }

        using (AmbientEventContext.Use(new EventContext(Tenant, ActorType.User, Jana)))
        {
            var envelope = factory.CreateChange(AuditKind.Create, "Identity.User", "1", Tenant, []);
            Assert.Equal("audit.entry.recorded", envelope.Type);
            Assert.Equal(Tenant, envelope.TenantId);
        }
    }

    [Fact]
    public void An_entry_of_an_entity_without_a_tenant_is_a_host_entry_and_a_resource_without_a_key_has_no_id()
    {
        using var host = Host();
        using var scope = host.CreateScope();
        var factory = scope.ServiceProvider.GetRequiredService<AuditEntryFactory>();

        using var context = AmbientEventContext.Use(new EventContext(null, ActorType.User, Jana));
        var envelope = factory.CreateChange(AuditKind.Create, "Tenants.Region", null, null, []);

        Assert.Equal("audit.host-entry.recorded", envelope.Type);
        Assert.Null(envelope.TenantId);
        Assert.False(envelope.Data.GetProperty("resource").TryGetProperty("id", out _));
        Assert.True(envelope.Data.GetProperty("tenantId").ValueKind == System.Text.Json.JsonValueKind.Null);
        Assert.Equal(envelope.Id.ToString(), envelope.Data.GetProperty("id").GetString());
    }
}

using System;
using System.Diagnostics;
using System.Text.Json;
using Eolent.Kernel.Events;
using Eolent.Kernel.Modules;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Tests.Events;

public sealed class EventEnvelopeTests
{
    private static readonly Guid Tenant = Guid.Parse("6b1f0f7e-3b0e-4b8c-8f6f-1a2d6f7c9e10");
    private static readonly Guid User = Guid.Parse("2c4e6a80-1f3b-4d5c-8e7a-9b0c1d2e3f40");
    private static readonly Guid Other = Guid.Parse("9a8b7c6d-5e4f-4a3b-8c2d-1e0f9a8b7c6d");

    private static EventEnvelopeFactory Factory(out ServiceProvider provider)
    {
        provider = TestHost.BuildWithPlatformModules();
        return provider.GetRequiredService<EventEnvelopeFactory>();
    }

    private static JsonElement Obj(string json) => JsonElement.Parse(json);

    [Fact]
    public void A_declared_event_gets_source_type_ids_tenant_actor_and_trace()
    {
        var factory = Factory(out var provider);
        using (provider)
        using (AmbientEventContext.Use(new EventContext(Tenant, ActorType.User, User)))
        {
            var envelope = factory.Create("identity.user.created", new { Email = "jana@example.com", DisplayName = "Jana" }, subject: Other.ToString());

            Assert.Equal(7, envelope.Id.Version);
            Assert.Equal("urn:eolent:module:identity", envelope.Source);
            Assert.Equal("identity.user.created", envelope.Type);
            Assert.Equal(Tenant, envelope.TenantId);
            Assert.Equal(ActorType.User, envelope.ActorType);
            Assert.Equal(User, envelope.ActorId);
            Assert.Matches("^00-[0-9a-f]{32}-[0-9a-f]{16}-0[01]$", envelope.TraceParent);
            Assert.Equal("https://schemas.example.com/events/events/user-created.schema.json", envelope.DataSchema);
            Assert.Equal("jana@example.com", envelope.Data.GetProperty("email").GetString());
        }
    }

    [Fact]
    public void A_JSON_field_in_the_data_leaves_without_members_named_like_secrets()
    {
        var factory = Factory(out var provider);
        using (provider)
        using (AmbientEventContext.Use(new EventContext(Tenant, ActorType.User, User)))
        {
            var attributes = Eolent.Kernel.Domain.JsonField.Parse("""{"colour":"red","password":"p","nested":{"token":"t","size":1}}""");

            var envelope = factory.Create("identity.user.created", new { Attributes = attributes }, subject: Other.ToString());

            Assert.Equal("""{"colour":"red","nested":{"size":1}}""", envelope.Data.GetProperty("attributes").GetRawText());
        }
    }

    [Fact]
    public void The_traceparent_is_that_of_the_current_activity()
    {
        var factory = Factory(out var provider);
        using (provider)
        using (AmbientEventContext.Use(new EventContext(Tenant, ActorType.System, null)))
        using (var activity = new Activity("request").Start())
        {
            activity.TraceStateString = "vendor=1";

            var envelope = factory.Create("identity.user.created", new { Email = "a@b.c" });

            Assert.Equal(activity.Id, envelope.TraceParent);
            Assert.Equal("vendor=1", envelope.TraceState);
        }
    }

    [Fact]
    public void An_event_about_data_that_is_not_tenant_scoped_has_no_tenantid_even_when_a_tenant_is_current()
    {
        var factory = Factory(out var provider);
        using (provider)
        using (AmbientEventContext.Use(new EventContext(Tenant, ActorType.System, null)))
        {
            var host = factory.Create("audit.host-entry.recorded", Obj("{}"));
            var scoped = factory.Create("audit.entry.recorded", Obj("{}"));

            Assert.Null(host.TenantId);
            Assert.Equal(Tenant, scoped.TenantId);
        }
    }

    [Fact]
    public void A_tenant_scoped_event_without_a_tenant_is_refused_and_a_host_event_needs_none()
    {
        var factory = Factory(out var provider);
        using (provider)
        {
            var refused = Assert.Throws<InvalidOperationException>(() => factory.Create("identity.user.created", new { Email = "a@b.c" }));
            var host = factory.Create("audit.host-entry.recorded", Obj("{}"));

            Assert.Contains("no tenant is established", refused.Message, StringComparison.Ordinal);
            Assert.Null(host.TenantId);
        }
    }

    [Fact]
    public void An_undeclared_event_type_is_refused()
    {
        var factory = Factory(out var provider);
        using (provider)
        using (AmbientEventContext.Use(new EventContext(Tenant, ActorType.System, null)))
        {
            Assert.Throws<InvalidOperationException>(() => factory.Create("identity.user.deleted", Obj("{}")));
            Assert.Throws<InvalidOperationException>(() => factory.Create("audit.entry.recorded.v9", Obj("{}")));
        }
    }

    [Theory]
    [InlineData("{ \"password\": \"x\" }")]
    [InlineData("{ \"apiKey\": \"x\" }")]
    [InlineData("{ \"user\": { \"resetToken\": \"x\" } }")]
    [InlineData("{ \"items\": [{ \"clientSecret\": \"x\" }] }")]
    [InlineData("{ \"PrivateKey\": \"x\" }")]
    public void Data_with_a_redacted_property_is_refused(string json)
    {
        var factory = Factory(out var provider);
        using (provider)
        using (AmbientEventContext.Use(new EventContext(Tenant, ActorType.System, null)))
        {
            Assert.Contains("redacts", Assert.Throws<InvalidOperationException>(() => factory.Create("identity.user.created", Obj(json))).Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Data_must_be_a_json_object()
    {
        var factory = Factory(out var provider);
        using (provider)
        using (AmbientEventContext.Use(new EventContext(Tenant, ActorType.System, null)))
        {
            Assert.Throws<InvalidOperationException>(() => factory.Create("identity.user.created", Obj("[1]")));
            Assert.Throws<InvalidOperationException>(() => factory.Create("identity.user.created", Obj("\"x\"")));
        }
    }

    [Fact]
    public void The_actor_rules_of_the_specification_hold()
    {
        var factory = Factory(out var provider);
        using (provider)
        {
            void Check(EventContext context, bool valid)
            {
                using (AmbientEventContext.Use(context))
                {
                    if (valid)
                    {
                        Assert.Equal(context.ActorType, factory.Create("identity.user.created", Obj("{}")).ActorType);
                    }
                    else
                    {
                        Assert.Throws<InvalidOperationException>(() => factory.Create("identity.user.created", Obj("{}")));
                    }
                }
            }

            Check(new EventContext(Tenant, ActorType.User, User), true);
            Check(new EventContext(Tenant, ActorType.Agent, Other, User), true);
            Check(new EventContext(Tenant, ActorType.System, null), true);
            Check(new EventContext(Tenant, ActorType.User, null), false);
            Check(new EventContext(Tenant, ActorType.User, User, Other), false);
            Check(new EventContext(Tenant, ActorType.Agent, Other), false);
            Check(new EventContext(Tenant, ActorType.System, User), false);
        }
    }

    [Fact]
    public void The_envelope_survives_a_round_trip_through_cloudevents_json()
    {
        var factory = Factory(out var provider);
        using (provider)
        using (AmbientEventContext.Use(new EventContext(Tenant, ActorType.Agent, Other, User)))
        {
            var envelope = factory.Create("identity.user.created", new { Email = "a@b.c" }, subject: "s1");

            var json = envelope.ToJson();
            var again = EventEnvelope.FromJson(json);

            using var document = JsonDocument.Parse(json);
            Assert.Equal("1.0", document.RootElement.GetProperty("specversion").GetString());
            Assert.Equal("application/json", document.RootElement.GetProperty("datacontenttype").GetString());
            Assert.Equal("agent", document.RootElement.GetProperty("actortype").GetString());
            Assert.Equal(User.ToString(), document.RootElement.GetProperty("onbehalfof").GetString());
            Assert.Equal(envelope.Id, again.Id);
            Assert.Equal(envelope.Time, again.Time);
            Assert.Equal(envelope.TenantId, again.TenantId);
            Assert.Equal(envelope.OnBehalfOf, again.OnBehalfOf);
            Assert.Equal(envelope.Data.GetRawText(), again.Data.GetRawText());
            Assert.Equal("s1", again.Subject);
        }
    }

    [Fact]
    public void Text_that_is_not_an_event_is_a_format_error()
    {
        Assert.Throws<FormatException>(() => EventEnvelope.FromJson("{ \"id\": \"x\" }"));
        Assert.Throws<FormatException>(() => EventEnvelope.FromJson("not json"));
    }

    [Fact]
    public void An_absolute_data_schema_that_is_not_strictly_well_formed_needs_no_base_uri()
    {
        var json = Samples.Changed("identity", m => m["events"]!.AsArray()[0]!["dataSchema"] = "https://schemas.example.com/user created.json");
        var services = new ServiceCollection();

        services.AddEolent(builder => builder.AddModule(new JsonModule(Samples.Json("tenants"))).AddModule(new JsonModule(json)));

        Assert.Contains(services, d => d.ServiceType == typeof(Eolent.Kernel.Modules.IModuleCatalog));
    }

    [Fact]
    public void A_relative_data_schema_without_a_base_uri_stops_the_application_at_startup()
    {
        var services = new ServiceCollection();

        var exception = Assert.Throws<Eolent.Kernel.Manifests.ManifestException>(() => services.AddEolent(builder => builder.AddModule(new JsonModule(Samples.Json("tenants"))).AddModule(new JsonModule(Samples.Json("identity")))));

        Assert.Contains("SchemaBaseUri", Assert.Single(exception.Problems), StringComparison.Ordinal);
    }
}

using System.Linq;
using System.Text.Json.Nodes;
using Eolent.Kernel.Manifests;

namespace Eolent.Kernel.Tests.Manifests;

public sealed class ManifestLoaderTests
{
    private static readonly ManifestOptions Defaults = new();

    [Theory]
    [InlineData("identity")]
    [InlineData("tenants")]
    [InlineData("audit")]
    [InlineData("localization")]
    [InlineData("jobs")]
    public void Every_hub_example_loads(string name)
    {
        var manifest = ManifestLoader.Load(Samples.Json(name), name);

        Assert.Equal(name, manifest.Name);
    }

    [Fact]
    public void The_identity_example_is_read_completely()
    {
        var manifest = ManifestLoader.Load(Samples.Json("identity"), "identity");

        Assert.Equal("0.2", manifest.ManifestVersion);
        Assert.Equal("tenants", Assert.Single(manifest.Dependencies).Name);
        Assert.Equal(">=0.1.0 <1.0.0", manifest.Dependencies[0].VersionRange);
        Assert.Contains(manifest.Permissions, p => p.Name == "Identity.Users.Create" && p.Parent == "Identity.Users" && p.Scope == PermissionScope.Tenant);
        var feature = Assert.Single(manifest.Features);
        Assert.Equal(ManifestValueType.Boolean, feature.ValueType);
        Assert.Equal(12, manifest.Settings[0].Default!.Value.GetInt32());
        Assert.Equal(ManifestValueType.WholeNumber, manifest.Settings[0].ValueType);
        Assert.Equal(SettingScope.Tenant, manifest.Settings[0].Scope);
        var user = manifest.Entities.Single(e => e.Name == "User");
        Assert.True(user.SoftDelete);
        Assert.Equal(["password"], user.SensitiveProperties);
        Assert.Equal(EventDirection.Publishes, Assert.Single(manifest.Events).Direction);
        Assert.Equal(AgentToolRisk.High, manifest.AgentTools.Single(t => t.Operation == "identityUsersDelete").Risk);
        Assert.True(manifest.AgentTools.Single(t => t.Operation == "identityUsersDelete").RequiresApproval);
    }

    [Fact]
    public void Defaults_of_the_schema_apply_when_a_property_is_absent()
    {
        var manifest = ManifestLoader.Load(Samples.Changed("identity", m =>
        {
            m["entities"] = new JsonArray(new JsonObject { ["name"] = "Thing" });
            m.Remove("operations");
            m.Remove("agentTools");
            m.Remove("events");
        }), "x");

        var thing = Assert.Single(manifest.Entities);
        Assert.Equal(Tenancy.TenantScoped, thing.Tenancy);
        Assert.True(thing.Auditing);
        Assert.False(thing.AuditReads);
        Assert.False(thing.SoftDelete);
    }

    [Fact]
    public void Text_that_is_not_json_is_reported_with_its_source()
    {
        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load("{ not json", "broken.json"));

        Assert.Equal("broken.json", exception.Subject);
        Assert.Contains("not valid JSON", Assert.Single(exception.Problems), System.StringComparison.Ordinal);
    }

    [Fact]
    public void A_schema_violation_names_where_it_is()
    {
        var json = Samples.Changed("identity", m => m["name"] = "Not A Name");

        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load(json, "x"));

        Assert.Contains(exception.Problems, problem => problem.StartsWith("/name:", System.StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{ "name": "a", "version": "0.1.0" }""")]
    [InlineData("""{ "manifestVersion": "0.1", "name": "a", "version": "0.1.0" }""")]
    [InlineData("""{ "manifestVersion": "0.2", "name": "a", "version": "0.1.0", "surprise": true }""")]
    [InlineData("""{ "manifestVersion": "0.2", "name": "a", "version": "1.0" }""")]
    public void Documents_the_schema_rejects_do_not_load(string json)
    {
        Assert.Throws<ManifestException>(() => ManifestLoader.Load(json, "x"));
    }

    [Fact]
    public void An_agent_tool_with_medium_risk_must_require_approval_by_the_schema()
    {
        var json = Samples.Changed("identity", m => m["agentTools"]!.AsArray().First(t => t!["operation"]!.GetValue<string>() == "identityUsersCreate")!["requiresApproval"] = false);

        Assert.Throws<ManifestException>(() => ManifestLoader.Load(json, "x"));
    }

    [Fact]
    public void Every_problem_is_listed_not_only_the_first()
    {
        var json = Samples.Changed("identity", m =>
        {
            m["permissions"]!.AsArray()[1]!["parent"] = "Identity.Nothing";
            m["events"]!.AsArray()[0]!["entity"] = "Ghost";
            m["errors"]!.AsArray()[0]!["code"] = "Other.Thing";
        });

        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load(json, "x"));

        Assert.True(exception.Problems.Count >= 3, string.Join("; ", exception.Problems));
        Assert.Contains(exception.Problems, p => p.Contains("undeclared parent", System.StringComparison.Ordinal));
        Assert.Contains(exception.Problems, p => p.Contains("undeclared entity \"Ghost\"", System.StringComparison.Ordinal));
        Assert.Contains(exception.Problems, p => p.Contains("must start with \"Identity.\"", System.StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("boolean", "5")]
    [InlineData("integer", "\"x\"")]
    [InlineData("string", "true")]
    public void A_feature_default_must_match_its_value_type(string valueType, string value)
    {
        var json = Samples.Minimal("shop").Replace("\"version\"", $"\"features\": [{{ \"name\": \"Shop.Thing\", \"valueType\": \"{valueType}\", \"default\": {value} }}], \"version\"", System.StringComparison.Ordinal);

        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load(json, "x"));

        Assert.Contains("does not match its valueType", Assert.Single(exception.Problems), System.StringComparison.Ordinal);
    }

    [Fact]
    public void A_setting_default_must_match_its_value_type_and_a_number_accepts_a_fraction()
    {
        var bad = Samples.Minimal("shop").Replace("\"version\"", "\"settings\": [{ \"name\": \"Shop.Rate\", \"valueType\": \"boolean\", \"default\": 1 }], \"version\"", System.StringComparison.Ordinal);
        var good = Samples.Minimal("shop").Replace("\"version\"", "\"settings\": [{ \"name\": \"Shop.Rate\", \"valueType\": \"number\", \"default\": 1.5 }], \"version\"", System.StringComparison.Ordinal);

        Assert.Throws<ManifestException>(() => ManifestLoader.Load(bad, "x"));
        Assert.Equal(ManifestValueType.Number, ManifestLoader.Load(good, "x").Settings[0].ValueType);
    }

    [Fact]
    public void A_secret_setting_loads_with_scope_global_or_tenant()
    {
        var json = Samples.Minimal("shop").Replace("\"version\"", "\"settings\": [{ \"name\": \"Shop.Register.ApiKey\", \"valueType\": \"secret\", \"scope\": \"tenant\" }, { \"name\": \"Shop.Bank.ClientSecret\", \"valueType\": \"secret\" }], \"version\"", System.StringComparison.Ordinal);

        var settings = ManifestLoader.Load(json, "x").Settings;

        Assert.All(settings, static s => Assert.Equal(ManifestValueType.Secret, s.ValueType));
        Assert.Equal(SettingScope.Tenant, settings[0].Scope);
        Assert.Equal(SettingScope.Global, settings[1].Scope);
    }

    [Theory]
    [InlineData("""{ "name": "Shop.Register.ApiKey", "valueType": "secret", "default": "abc" }""")]
    [InlineData("""{ "name": "Shop.Register.ApiKey", "valueType": "secret", "scope": "user" }""")]
    public void A_secret_setting_has_no_default_and_no_user_scope(string setting)
    {
        var json = Samples.Minimal("shop").Replace("\"version\"", $"\"settings\": [{setting}], \"version\"", System.StringComparison.Ordinal);

        Assert.Throws<ManifestException>(() => ManifestLoader.Load(json, "x"));
    }

    [Fact]
    public void A_feature_cannot_be_a_secret()
    {
        var json = Samples.Minimal("shop").Replace("\"version\"", "\"features\": [{ \"name\": \"Shop.Thing\", \"valueType\": \"secret\" }], \"version\"", System.StringComparison.Ordinal);

        Assert.Throws<ManifestException>(() => ManifestLoader.Load(json, "x"));
    }

    [Fact]
    public void Names_must_start_with_the_pascal_cased_module_name()
    {
        var json = Samples.Minimal("user-admin").Replace("\"version\"", "\"permissions\": [{ \"name\": \"UserAdmin.Users.Read\" }, { \"name\": \"User.Admin.Read\" }], \"version\"", System.StringComparison.Ordinal);

        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load(json, "x"));

        Assert.Equal("permission \"User.Admin.Read\" must start with \"UserAdmin.\"", Assert.Single(exception.Problems));
    }

    [Fact]
    public void The_reserved_namespace_is_refused()
    {
        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load(Samples.Minimal("eolent.core"), "x"));

        Assert.Contains("reserved namespace", Assert.Single(exception.Problems), System.StringComparison.Ordinal);
    }

    [Fact]
    public void A_permission_cycle_is_reported()
    {
        var json = Samples.Changed("identity", m =>
        {
            m["permissions"]!.AsArray()[0]!["parent"] = "Identity.Users.Create";
            m["permissions"]!.AsArray()[2]!["parent"] = "Identity.Users";
        });

        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load(json, "x"));

        Assert.Equal(2, exception.Problems.Count(p => p.Contains("cyclic parent chain", System.StringComparison.Ordinal)));
        Assert.DoesNotContain(exception.Problems, p => p.Contains("\"Identity.Roles\"", System.StringComparison.Ordinal));
    }

    [Fact]
    public void An_operation_tenancy_must_match_its_entity()
    {
        var json = Samples.Changed("identity", m => m["operations"]!.AsArray()[0]!["tenancy"] = "none");

        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load(json, "x"));

        Assert.Contains(exception.Problems, p => p.Contains("has tenancy \"none\" but its entity \"User\" has \"tenantScoped\"", System.StringComparison.Ordinal));
    }

    [Fact]
    public void A_delete_agent_tool_must_be_high_risk_and_a_changing_tool_cannot_be_low()
    {
        var json = Samples.Changed("identity", m =>
        {
            var tools = m["agentTools"]!.AsArray();
            tools.First(t => t!["operation"]!.GetValue<string>() == "identityUsersDelete")!["risk"] = "medium";
            var create = tools.First(t => t!["operation"]!.GetValue<string>() == "identityUsersCreate")!;
            create["risk"] = "low";
            create.AsObject().Remove("requiresApproval");
        });

        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load(json, "x"));

        Assert.Contains(exception.Problems, p => p.Contains("must have risk \"high\"", System.StringComparison.Ordinal));
        Assert.Contains(exception.Problems, p => p.Contains("cannot have risk \"low\"", System.StringComparison.Ordinal));
    }

    [Fact]
    public void A_published_event_must_start_with_the_module_name()
    {
        var json = Samples.Changed("identity", m => m["events"]!.AsArray()[0]!["name"] = "tenants.user.created");

        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load(json, "x"));

        Assert.Contains("must start with \"identity.\"", Assert.Single(exception.Problems), System.StringComparison.Ordinal);
    }

    [Fact]
    public void Audit_reads_are_refused_until_the_host_supports_them()
    {
        var json = Samples.Changed("identity", m => m["entities"]!.AsArray()[0]!.AsObject()["auditReads"] = true);

        var refused = Assert.Throws<ManifestException>(() => ManifestLoader.Load(json, "x", Defaults));
        var accepted = ManifestLoader.Load(json, "x", new ManifestOptions { SupportsAuditReads = true });

        Assert.Contains("auditReads", Assert.Single(refused.Problems), System.StringComparison.Ordinal);
        Assert.True(accepted.Entities[0].AuditReads);
    }

    private static string WithPermission(string name, bool host)
        => Samples.Changed("identity", m => m["permissions"]!.AsArray().Add(new JsonObject { ["name"] = name, ["heldByEveryone"] = true, ["scope"] = host ? "host" : "tenant" }));

    [Fact]
    public void A_listed_tenant_permission_may_be_held_by_everyone_and_the_model_says_so()
    {
        var manifest = ManifestLoader.Load(WithPermission("Identity.People.Read", host: false), "x");

        Assert.True(manifest.Permissions.Single(p => p.Name == "Identity.People.Read").HeldByEveryone);
        Assert.All(manifest.Permissions.Where(p => p.Name != "Identity.People.Read"), p => Assert.False(p.HeldByEveryone));
    }

    [Fact]
    public void The_list_of_permissions_held_by_everyone_is_the_spec_list_and_only_it()
        => Assert.Equal(["Identity.People.Read"], Eolent.Kernel.Authorization.EveryonePermissions.Allowed);

    [Fact]
    public void A_permission_off_the_list_cannot_be_held_by_everyone()
    {
        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load(WithPermission("Identity.Users.Export", host: false), "x"));

        Assert.Contains("is not on the list", Assert.Single(exception.Problems), System.StringComparison.Ordinal);
    }

    [Fact]
    public void A_host_permission_cannot_be_held_by_everyone()
    {
        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load(WithPermission("Identity.People.Read", host: true), "x"));

        Assert.Contains("only a tenant permission can be", Assert.Single(exception.Problems), System.StringComparison.Ordinal);
    }

    [Fact]
    public void The_list_can_be_replaced_by_the_kernel_tests_only()
    {
        var options = new ManifestOptions { EveryonePermissionList = new System.Collections.Generic.HashSet<string> { "Identity.Users.Export" } };

        var manifest = ManifestLoader.Load(WithPermission("Identity.Users.Export", host: false), "x", options);

        Assert.True(manifest.Permissions.Single(p => p.Name == "Identity.Users.Export").HeldByEveryone);
        var property = typeof(ManifestOptions).GetProperty("EveryonePermissionList", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(property);
        Assert.False(property.GetMethod!.IsPublic);
    }

    private static string WithBoundUser(string method, bool heldByEveryone)
        => Samples.Changed("identity", m =>
        {
            m["entities"]!.AsArray()[0]!.AsObject()["tenancy"] = "boundTenant";
            m["permissions"]!.AsArray().Add(new JsonObject { ["name"] = "Identity.People.Read", ["heldByEveryone"] = heldByEveryone });
            m["operations"]!.AsArray().Add(new JsonObject { ["operationId"] = "identityPeopleDo", ["method"] = method, ["path"] = "/api/v1/people", ["permission"] = "Identity.People.Read", ["entity"] = "User" });
        });

    [Fact]
    public void A_boundTenant_entity_is_declared_with_tenantScoped_operations()
    {
        var manifest = ManifestLoader.Load(WithBoundUser("GET", heldByEveryone: true), "x");

        Assert.Equal(Tenancy.BoundTenant, manifest.Entities[0].Tenancy);
        Assert.All(manifest.Operations.Where(o => o.Entity == "User"), o => Assert.Equal(Tenancy.TenantScoped, o.Tenancy));
    }

    [Fact]
    public void A_permission_held_by_everyone_cannot_change_a_boundTenant_entity()
    {
        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load(WithBoundUser("POST", heldByEveryone: true), "x"));

        Assert.Contains("held by everyone", Assert.Single(exception.Problems), System.StringComparison.Ordinal);
        Assert.NotNull(ManifestLoader.Load(WithBoundUser("POST", heldByEveryone: false), "x"));
    }

    [Fact]
    public void A_permission_that_creates_boundTenant_rows_is_not_shared_with_an_operation_of_another_entity_or_of_none()
    {
        string With(string other, bool withEntity = true) => Samples.Changed("identity", m =>
        {
            var entities = m["entities"]!.AsArray();
            entities[0]!.AsObject()["tenancy"] = "boundTenant";
            entities.Add(new JsonObject { ["name"] = "Note", ["tenancy"] = "tenantScoped" });
            m["permissions"]!.AsArray().Add(new JsonObject { ["name"] = "Identity.People.Create" });
            m["permissions"]!.AsArray().Add(new JsonObject { ["name"] = "Identity.Notes.Create" });
            m["operations"]!.AsArray().Add(new JsonObject { ["operationId"] = "identityPeopleCreate", ["method"] = "POST", ["path"] = "/api/v1/people", ["permission"] = "Identity.People.Create", ["entity"] = "User" });
            var notes = new JsonObject { ["operationId"] = "identityNotesCreate", ["method"] = "POST", ["path"] = "/api/v1/notes", ["permission"] = other };
            if (withEntity)
            {
                notes["entity"] = "Note";
            }

            m["operations"]!.AsArray().Add(notes);
        });

        var problem = Assert.Single(Assert.Throws<ManifestException>(() => ManifestLoader.Load(With("Identity.People.Create"), "x")).Problems);
        Assert.Contains("\"identityNotesCreate\"", problem, System.StringComparison.Ordinal);
        Assert.Contains("\"identityNotesCreate\" has the permission", Assert.Single(Assert.Throws<ManifestException>(() => ManifestLoader.Load(With("Identity.People.Create", withEntity: false), "x")).Problems), System.StringComparison.Ordinal);
        Assert.NotNull(ManifestLoader.Load(With("Identity.Notes.Create"), "x"));
        Assert.NotNull(ManifestLoader.Load(With("Identity.Notes.Create", withEntity: false), "x"));
    }

    [Fact]
    public void An_operation_of_a_boundTenant_entity_is_not_of_no_tenant()
    {
        var json = Samples.Changed("identity", m =>
        {
            m["entities"]!.AsArray()[0]!.AsObject()["tenancy"] = "boundTenant";
            m["operations"]!.AsArray()[0]!.AsObject()["tenancy"] = "none";
        });

        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load(json, "x"));

        Assert.Contains(exception.Problems, p => p.Contains("\"boundTenant\"", System.StringComparison.Ordinal));
    }

    [Fact]
    public void The_embedded_schema_is_the_manifest_format_the_kernel_reads()
    {
        using var stream = typeof(ManifestLoader).Assembly.GetManifestResourceStream("Eolent.Kernel.module.schema.json");
        Assert.NotNull(stream);
        using var schema = System.Text.Json.JsonDocument.Parse(stream);

        var version = schema.RootElement.GetProperty("properties").GetProperty("manifestVersion").GetProperty("const").GetString();

        Assert.Equal(ManifestOptions.SupportedManifestVersion, version);
    }

    private static string Importing(string permissions, string operations = "")
        => $$"""
            { "manifestVersion": "0.2", "name": "shop", "version": "0.1.0",
              "permissions": [ { "name": "Shop.Orders", "displayName": "Orders" } {{permissions}} ],
              "entities": [ { "name": "Order", "import": true } ] {{operations}} }
            """;

    private const string CreateOperation = """
        , "operations": [ { "operationId": "shopOrdersCreate", "method": "POST", "path": "/api/v1/orders", "permission": "Shop.Orders.Create", "tenancy": "tenantScoped", "entity": "Order" } ]
        """;

    [Fact]
    public void An_entity_that_is_imported_needs_the_tenant_permission_of_the_import()
    {
        var loaded = ManifestLoader.Load(Importing(""", { "name": "Shop.Orders.Import", "parent": "Shop.Orders" }"""), "x");
        Assert.True(Assert.Single(loaded.Entities).Import);

        foreach (var permissions in new[] { string.Empty, """, { "name": "Shop.Orders.Import", "parent": "Shop.Orders", "scope": "host" }""" })
        {
            var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load(Importing(permissions), "x"));
            Assert.Contains(exception.Problems, static p => p.Contains("Import", System.StringComparison.Ordinal));
        }
    }

    [Fact]
    public void The_permission_of_the_import_is_that_of_the_entity_that_the_create_operation_names()
    {
        const string Other = """, { "name": "Shop.Orders.Create", "parent": "Shop.Orders" }, { "name": "Shop.Lines", "displayName": "Lines" }, { "name": "Shop.Lines.Import", "parent": "Shop.Lines" }""";

        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load(Importing(Other, CreateOperation), "x"));

        Assert.Contains(exception.Problems, static p => p.Contains("Shop.Orders.Import", System.StringComparison.Ordinal));
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>The checks of spec/api-conventions.md section 9 that the code makes on its own operations.</summary>
public sealed class OpenApiChecksTests
{
    private sealed class Shop : IEolentModule
    {
        private const string Manifest = """
            { "manifestVersion": "0.2", "name": "user-admin", "version": "0.1.0",
              "permissions": [{ "name": "UserAdmin.Users" }],
              "features": [{ "name": "UserAdmin.Premium", "valueType": "boolean", "default": false }, { "name": "UserAdmin.Limit", "valueType": "integer", "default": 1 }],
              "entities": [{ "name": "User" }] }
            """;

        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(Manifest, "user-admin", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private static IModuleCatalog Catalog()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEolent(b => b.AddModule(new Shop()));
        return services.BuildServiceProvider().GetRequiredService<IModuleCatalog>();
    }

    private static DeclaredOperation Operation(string id = "userAdminUsersList", string path = "/api/v1/users", string module = "user-admin", string? permission = "UserAdmin.Users", string? feature = null, Tenancy tenancy = Tenancy.TenantScoped, string? entity = "User")
        => new(module, id, "GET", path, null, permission, feature, tenancy, entity, new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(path), 0, EndpointMetadataCollection.Empty, null));

    [Fact]
    public void A_conforming_operation_has_no_problems_and_the_module_part_follows_the_conversion()
    {
        Assert.Empty(OpenApiChecks.Check([Operation(), Operation("userAdminUsersGet", "/api/v1/users/{userId}"), Operation("userAdminUsersDeactivate", "/api/v1/users/{userId}/actions/deactivate")], Catalog()));
        Assert.Equal("userAdmin", ManifestNaming.CamelModule("user-admin"));
        Assert.Equal("billingInvoices", ManifestNaming.CamelModule("billing.invoices"));
    }

    [Theory]
    [InlineData("userAdminUsersList", "/api/v1/users", "operationId")]
    [InlineData("usersList", "/api/v1/other", "followed by PascalCase")]
    [InlineData("userAdmin", "/api/v1/other", "followed by PascalCase")]
    [InlineData("useradminUsersList", "/api/v1/other", "followed by PascalCase")]
    [InlineData("userAdminUsersX", "/api/v2/users", "not /api/v1/")]
    [InlineData("userAdminUsersY", "/api/v1/Users", "lower-case hyphenated")]
    [InlineData("userAdminUsersZ", "/api/v1/users/{userId}/actions/{action}", "templated verb")]
    public void A_name_or_path_that_does_not_follow_the_profile_is_reported(string id, string path, string expected)
    {
        var operations = id == "userAdminUsersList" ? [Operation(), Operation()] : new List<DeclaredOperation> { Operation(id, path) };

        var problems = OpenApiChecks.Check(operations, Catalog());

        Assert.Contains(problems, p => p.Contains(expected, StringComparison.Ordinal));
    }

    private static RouteEndpoint Endpoint(string path, string[] methods, EolentOperationAttribute? operation)
    {
        object[] metadata = operation is null ? [new HttpMethodMetadata(methods)] : [operation, new HttpMethodMetadata(methods)];
        return new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(path), 0, new EndpointMetadataCollection(metadata), null);
    }

    [Fact]
    public void An_endpoint_under_the_api_that_is_not_declared_or_that_is_mapped_for_several_methods_is_reported()
    {
        var declared = new EolentOperationAttribute("user-admin", "userAdminUsersList", Tenancy.TenantScoped, "User", null);
        var source = new DefaultEndpointDataSource(
            Endpoint("/api/v1/users", ["GET"], declared),
            Endpoint("/api/v1/secret", ["GET"], null),
            Endpoint("/api/v1/both", ["GET", "POST"], new EolentOperationAttribute("user-admin", "userAdminBothList", Tenancy.TenantScoped, null, null)),
            Endpoint("/health", ["GET"], null));

        var problems = OpenApiChecks.Check([source], Catalog());

        Assert.Contains(problems, static p => p.Contains("\"/api/v1/secret\"", StringComparison.Ordinal) && p.Contains("not declared", StringComparison.Ordinal));
        Assert.Contains(problems, static p => p.Contains("userAdminBothList", StringComparison.Ordinal) && p.Contains("several", StringComparison.Ordinal));
        Assert.DoesNotContain(problems, static p => p.Contains("/health", StringComparison.Ordinal));
        Assert.DoesNotContain(problems, static p => p.Contains("userAdminUsersList", StringComparison.Ordinal));
    }

    [Fact]
    public void A_public_endpoint_that_the_host_mapped_is_left_alone_and_any_other_is_still_reported()
    {
        // The handler of the host's is in an assembly without a module (the class library stands for the host); this assembly holds modules.
        var ofTheHost = typeof(Uri).GetMethod(nameof(Uri.ToString), Type.EmptyTypes)!;
        var ofAModule = ((Func<string>)(static () => "secret")).Method;

        var problems = OpenApiChecks.Check(
            [
                new DefaultEndpointDataSource(
                    WithHandler("/api/v1/login", ofTheHost, new AllowAnonymousAttribute()),
                    WithHandler("/api/v1/closed", ofTheHost),
                    WithHandler("/api/v1/secret", ofAModule, new AllowAnonymousAttribute())),
            ],
            Catalog());

        Assert.Equal(2, problems.Count);
        Assert.Contains("\"/api/v1/closed\"", problems[0], StringComparison.Ordinal);
        Assert.Contains("\"/api/v1/secret\"", problems[1], StringComparison.Ordinal);

        static RouteEndpoint WithHandler(string path, MethodInfo handler, params object[] metadata)
            => new(_ => Task.CompletedTask, RoutePatternFactory.Parse(path), 0, new EndpointMetadataCollection([handler, new HttpMethodMetadata(["POST"]), .. metadata]), null);
    }

    // The check is about /api/v1/ only. An application may map ordinary endpoints beside it (another API with its own contract,
    // under /api/ or anywhere else) with the kernel's own security helpers and no EolentOperation: the check does not report them.
    // A change that widens the prefix (to /api/, say) fails this test.
    [Fact]
    public void The_check_covers_api_v1_only_so_undeclared_endpoints_beside_it_are_not_reported()
    {
        var source = new DefaultEndpointDataSource(
            Endpoint("/api/users", ["POST"], null),
            Endpoint("/api/users/login", ["POST"], null),
            Endpoint("/api/articles/{slug}", ["GET", "PUT"], null),
            Endpoint("/api/user", ["GET"], null),
            Endpoint("/api/v1x/other", ["GET"], null),
            Endpoint("/api/v10/other", ["GET"], null),
            Endpoint("/api/v1/x", ["GET"], null));

        var problems = OpenApiChecks.Check([source], Catalog());

        var problem = Assert.Single(problems);
        Assert.Contains("\"/api/v1/x\"", problem, StringComparison.Ordinal);
        Assert.Contains("not declared", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_non_get_operation_must_say_what_it_answers()
    {
        var operation = new EolentOperationAttribute("user-admin", "userAdminUsersCreate", Tenancy.TenantScoped, "User", null);
        var silent = new DefaultEndpointDataSource(Endpoint("/api/v1/users", ["POST"], operation));
        var saying = new DefaultEndpointDataSource(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/api/v1/users"), 0, new EndpointMetadataCollection(operation, new HttpMethodMetadata(["POST"]), new ProducesResponseTypeMetadata(201)), null));

        Assert.Contains(OpenApiChecks.Check([silent], Catalog()), static p => p.Contains("does not declare its success status", StringComparison.Ordinal));
        Assert.DoesNotContain(OpenApiChecks.Check([saying], Catalog()), static p => p.Contains("success status", StringComparison.Ordinal));
    }

    [Fact]
    public void An_operation_that_retries_a_lost_race_cannot_also_be_idempotent()
    {
        var operation = new EolentOperationAttribute("shop", "shopThingsUpdate", Tenancy.TenantScoped, "Thing", null);
        EndpointMetadataCollection Metadata(params object[] more) => new([operation, new HttpMethodMetadata(["PUT"]), new ProducesResponseTypeMetadata(204), .. more]);
        var both = new DefaultEndpointDataSource(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/api/v1/things/{id}"), 0, Metadata(new EolentRetriesOnConflictAttribute(), new EolentIdempotentAttribute()), null));
        var retryingOnly = new DefaultEndpointDataSource(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/api/v1/things/{id}"), 0, Metadata(new EolentRetriesOnConflictAttribute()), null));

        Assert.Contains(OpenApiChecks.Check([both], Catalog()), static p => p.Contains("both RetriesOnConflict and Idempotent", StringComparison.Ordinal));
        Assert.DoesNotContain(OpenApiChecks.Check([retryingOnly], Catalog()), static p => p.Contains("RetriesOnConflict", StringComparison.Ordinal));
        var guarded = new DefaultEndpointDataSource(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/api/v1/things/{id}"), 0, Metadata(new EolentRetriesOnConflictAttribute(), new EolentIfMatchAttribute()), null));
        Assert.Contains(OpenApiChecks.Check([guarded], Catalog()), static p => p.Contains("both RetriesOnConflict and RequiresIfMatch", StringComparison.Ordinal));
    }

    [Fact]
    public void A_status_declared_twice_and_a_path_segment_with_a_dot_are_reported()
    {
        var operation = new EolentOperationAttribute("user-admin", "userAdminUsersGet", Tenancy.TenantScoped, "User", null);
        var twice = new DefaultEndpointDataSource(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/api/v1/users"), 0, new EndpointMetadataCollection(operation, new HttpMethodMetadata(["GET"]), new ProducesResponseTypeMetadata(200), new EolentResponseSchemaAttribute(200, new System.Text.Json.Nodes.JsonObject())), null));

        Assert.Contains(OpenApiChecks.Check([twice], Catalog()), static p => p.Contains("more than once", StringComparison.Ordinal));
        Assert.Contains(OpenApiChecks.Check([Operation(id: "userAdminUsersDotted", path: "/api/v1/user.list")], Catalog()), static p => p.Contains("lower-case hyphenated", StringComparison.Ordinal));
    }

    [Fact]
    public void A_permission_feature_entity_or_module_that_is_not_declared_is_reported()
    {
        var catalog = Catalog();

        Assert.Contains(OpenApiChecks.Check([Operation(permission: "Other.Thing")], catalog), static p => p.Contains("does not declare", StringComparison.Ordinal));
        Assert.Contains(OpenApiChecks.Check([Operation(feature: "UserAdmin.Limit")], catalog), static p => p.Contains("as a boolean", StringComparison.Ordinal));
        Assert.Contains(OpenApiChecks.Check([Operation(feature: "UserAdmin.Premium", tenancy: Tenancy.None)], catalog), static p => p.Contains("belongs on tenantScoped", StringComparison.Ordinal));
        Assert.Contains(OpenApiChecks.Check([Operation(entity: "Ghost")], catalog), static p => p.Contains("entity", StringComparison.Ordinal));
        Assert.Contains(OpenApiChecks.Check([Operation(module: "ghost", id: "ghostUsersList")], catalog), static p => p.Contains("not installed", StringComparison.Ordinal));
        Assert.Empty(OpenApiChecks.Check([Operation(feature: "UserAdmin.Premium")], catalog));
    }

    private static DeclaredOperation Declared(string id, string path, string? summary = null)
        => new("user-admin", id, "GET", path, summary, "UserAdmin.Users", null, Tenancy.TenantScoped, "User", new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(path), 0, EndpointMetadataCollection.Empty, null));

    private sealed class Listing(string operationsJson) : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options)
        {
            var json = "{ \"manifestVersion\": \"0.2\", \"name\": \"user-admin\", \"version\": \"0.1.0\", \"permissions\": [{ \"name\": \"UserAdmin.Users\" }], \"entities\": [{ \"name\": \"User\" }], \"operations\": " + operationsJson + " }";
            return ManifestLoader.Load(json, "user-admin", options);
        }

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private static IModuleCatalog CatalogWith(string operationsJson)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEolent(b => b.AddModule(new Listing(operationsJson)));
        return services.BuildServiceProvider().GetRequiredService<IModuleCatalog>();
    }

    [Fact]
    public void The_generated_manifest_operations_say_what_the_code_declares_and_the_check_finds_every_kind_of_drift()
    {
        var code = new List<DeclaredOperation> { Declared("userAdminUsersList", "/api/v1/users", "The users."), Declared("userAdminUsersGet", "/api/v1/users/{userId}") };

        var generated = ManifestOperations.Generate(code, "user-admin");
        var matching = CatalogWith(generated.ToJsonString());

        Assert.Equal(2, generated.Count);
        Assert.Equal("The users.", generated[0]!["description"]!.GetValue<string>());
        Assert.Equal("tenantScoped", generated[0]!["tenancy"]!.GetValue<string>());
        Assert.Empty(ManifestOperations.Check(code, matching));

        // Missing in the manifest, extra in the manifest, and a field that differs.
        Assert.Contains(ManifestOperations.Check(code, CatalogWith("[]")), static p => p.Contains("does not list the operation \"userAdminUsersList\"", StringComparison.Ordinal));
        Assert.Contains(ManifestOperations.Check([], matching), static p => p.Contains("does not declare", StringComparison.Ordinal));
        var changed = code.Select(static o => o with { Summary = o.Summary is null ? null : "Other words." }).ToList();
        Assert.Contains(ManifestOperations.Check(changed, matching), static p => p.Contains("description is \"The users.\" in the manifest and \"Other words.\" in the code", StringComparison.Ordinal));
    }

    [Fact]
    public void A_duplicate_operation_is_reported_by_the_manifest_check_not_thrown()
    {
        var twice = new List<DeclaredOperation> { Declared("userAdminUsersList", "/api/v1/users"), Declared("userAdminUsersList", "/api/v1/other") };
        var catalog = CatalogWith(ManifestOperations.Generate([Declared("userAdminUsersList", "/api/v1/users")], "user-admin").ToJsonString());

        var problems = ManifestOperations.Check(twice, catalog);

        Assert.Contains(problems, static p => p.Contains("more than once", StringComparison.Ordinal));
    }

    [Fact]
    public void Update_rewrites_only_the_operations_of_a_manifest_file_and_changes_nothing_when_they_agree()
    {
        var path = Path.Combine(Path.GetTempPath(), "eolent-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{ \"name\": \"user-admin\", \"version\": \"0.1.0\", \"displayName\": \"Users\", \"operations\": [{ \"operationId\": \"old\", \"method\": \"GET\", \"path\": \"/api/v1/old\" }] }");
            var code = new List<DeclaredOperation> { Declared("userAdminUsersList", "/api/v1/users") };

            var first = ManifestOperations.Update(path, code, "user-admin");
            var second = ManifestOperations.Update(path, code, "user-admin");

            Assert.True(first);
            Assert.False(second);
            var text = File.ReadAllText(path);
            Assert.Contains("\"displayName\": \"Users\"", text, StringComparison.Ordinal);
            Assert.Contains("userAdminUsersList", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\"old\"", text, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_file_in_and_out_is_described_as_binary_content()
    {
        var operation = new EolentOperationAttribute("demo", "demoThingFilesCreate", Tenancy.TenantScoped, null, null);
        var endpoint = new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/api/v1/things/{id}/files"), 0,
            new EndpointMetadataCollection(operation, new HttpMethodMetadata(["POST"]), new Microsoft.AspNetCore.Http.Metadata.AcceptsMetadata(["multipart/form-data"], typeof(Microsoft.AspNetCore.Http.IFormFile)), new ProducesResponseTypeMetadata(200, typeof(System.IO.Stream))), null);
        var described = OpenApiDocument.Build([new DefaultEndpointDataSource(endpoint)], new OpenApiOptions())["paths"]!["/api/v1/things/{id}/files"]!["post"]!;

        var body = described["requestBody"]!["content"]!["multipart/form-data"]!["schema"]!;
        Assert.Equal("""{"type":"object","required":["file"],"properties":{"file":{"type":"string","format":"binary"}}}""", body.ToJsonString());
        Assert.Equal("""{"*/*":{"schema":{"type":"string","format":"binary"}}}""", described["responses"]!["200"]!["content"]!.ToJsonString());
    }
}

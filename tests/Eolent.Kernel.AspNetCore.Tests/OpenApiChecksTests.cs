using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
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
    public void A_non_get_operation_must_say_what_it_answers()
    {
        var operation = new EolentOperationAttribute("user-admin", "userAdminUsersCreate", Tenancy.TenantScoped, "User", null);
        var silent = new DefaultEndpointDataSource(Endpoint("/api/v1/users", ["POST"], operation));
        var saying = new DefaultEndpointDataSource(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/api/v1/users"), 0, new EndpointMetadataCollection(operation, new HttpMethodMetadata(["POST"]), new ProducesResponseTypeMetadata(201)), null));

        Assert.Contains(OpenApiChecks.Check([silent], Catalog()), static p => p.Contains("does not declare its success status", StringComparison.Ordinal));
        Assert.DoesNotContain(OpenApiChecks.Check([saying], Catalog()), static p => p.Contains("success status", StringComparison.Ordinal));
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
}

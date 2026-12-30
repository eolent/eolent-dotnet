using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>The description through the real pipeline, for the kernel's own stopgap operation.</summary>
public sealed class OpenApiPipelineTests
{
    private sealed class Named(string name) : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load($$"""{ "manifestVersion": "0.2", "name": "{{name}}", "version": "0.1.0" }""", name, options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private sealed class Directory : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    private static async Task<IHost> StartAsync(string module, string? accessModule)
    {
        return await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddRouting();
                services.AddEolent(b => b.AddModule(new Named(module)));
                services.AddEolentTenancy();
                services.AddEolentAuthorization();
                services.AddSingleton<ITenantDirectory, Directory>();
                services.AddSingleton<IGrantStore, InMemoryGrantStore>();
                services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
            })
            .Configure(app =>
            {
                app.UseEolentProblemDetails();
                app.UseRouting();
                app.UseEndpoints(endpoints =>
                {
                    if (accessModule is null)
                    {
                        endpoints.MapEolentAccess();
                    }
                    else
                    {
                        endpoints.MapEolentAccess(accessModule);
                    }

                    endpoints.MapEolentOpenApi(options => options.CheckManifests = false);
                });
            })).StartAsync();
    }

    // An update without a precondition declares that it repeats a lost race and then answers 503; one with If-Match keeps its 412 and does not.
    private static async Task<JsonElement> DescribeUpdatesAsync()
    {
        using var host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddRouting();
                services.AddEolent(b => b.AddModule(new Named("shop")));
                services.AddEolentTenancy();
                services.AddEolentAuthorization();
                services.AddSingleton<ITenantDirectory, Directory>();
                services.AddSingleton<IGrantStore, InMemoryGrantStore>();
                services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
            })
            .Configure(app =>
            {
                app.UseEolentProblemDetails();
                app.UseRouting();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapPut("/api/v1/things/{id}", (string id) => Results.NoContent()).Produces(204).EolentOperation("shop", "shopThingsUpdate", Tenancy.None).RetriesOnConflict();
                    endpoints.MapPut("/api/v1/guarded/{id}", (string id) => Results.NoContent()).Produces(204).EolentOperation("shop", "shopGuardedUpdate", Tenancy.None).RequiresIfMatch();
                    endpoints.MapPatch("/api/v1/patched/{id}", (string id) => Results.NoContent()).Accepts<PatchBody>("application/merge-patch+json", "application/json").Produces(204).EolentOperation("shop", "shopPatchedUpdate", Tenancy.None);
                    endpoints.MapGet("/api/v1/links/{token}", (string token) => Results.Ok()).EolentOperation("shop", "shopLinksOpen", Tenancy.None, null, "Open a link once; a used or unknown link is 410.").ProducesProblem(StatusCodes.Status410Gone).EolentImported();
                    endpoints.MapGet("/api/v1/holds/{id}", (string id) => Results.Ok()).EolentOperation("shop", "shopHoldsGet", Tenancy.None, null, "A hold; a released hold answers 409 with the hold that replaced it.").Produces<HoldConflict>(StatusCodes.Status409Conflict);
                    endpoints.MapPost("/api/v1/delegations", () => Results.Created("/x", null)).Produces(201).EolentOperation("shop", "shopDelegationsCreate", Tenancy.None, null, "Create a delegation; answers 422 when the delegation is not valid.").ProducesProblem(StatusCodes.Status422UnprocessableEntity).Idempotent();
                    endpoints.MapPost("/api/v1/holds", () => Results.Created("/x", null)).Produces(201).EolentOperation("shop", "shopHoldsCreate", Tenancy.None, null, "Create a hold; a hold that cannot be created answers 422 with the reason.").Produces<HoldConflict>(StatusCodes.Status422UnprocessableEntity).Idempotent();
                    endpoints.MapPost("/api/v1/transfers", () => Results.Created("/x", null)).Produces(201).EolentOperation("shop", "shopTransfersCreate", Tenancy.None, null, "Move a hold to another order.").ProducesProblem(StatusCodes.Status422UnprocessableEntity).WithResponseDescription(StatusCodes.Status422UnprocessableEntity, "Answers 422 when the hold cannot be moved.").Idempotent();
                    endpoints.MapPost("/api/v1/orders", () => Results.Created("/x", null)).Produces(201).EolentOperation("shop", "shopOrdersCreate", Tenancy.None).Idempotent();
                    endpoints.MapEolentOpenApi(options => options.CheckManifests = false);
                });
            })).StartAsync();
        var response = await host.GetTestClient().GetAsync(new Uri("/openapi/v1.json", UriKind.Relative));
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return JsonElement.Parse(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_update_that_retries_a_lost_race_declares_the_503_and_a_guarded_one_declares_the_412_instead()
    {
        var doc = await DescribeUpdatesAsync();

        var retrying = doc.GetProperty("paths").GetProperty("/api/v1/things/{id}").GetProperty("put").GetProperty("responses");
        Assert.True(retrying.TryGetProperty("503", out var unavailable));
        Assert.Contains("Retry-After", unavailable.GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.False(retrying.TryGetProperty("412", out _));

        var guarded = doc.GetProperty("paths").GetProperty("/api/v1/guarded/{id}").GetProperty("put").GetProperty("responses");
        Assert.True(guarded.TryGetProperty("412", out _));
        Assert.False(guarded.TryGetProperty("503", out _));
    }

    [Fact]
    public async Task Every_body_of_a_patch_is_a_merge_patch_so_no_content_type_lists_required_properties()
    {
        var doc = await DescribeUpdatesAsync();

        var content = doc.GetProperty("paths").GetProperty("/api/v1/patched/{id}").GetProperty("patch").GetProperty("requestBody").GetProperty("content");
        foreach (var type in new[] { "application/merge-patch+json", "application/json" })
        {
            var schema = content.GetProperty(type).GetProperty("schema");
            Assert.False(schema.TryGetProperty("required", out _), type);
            Assert.True(schema.GetProperty("properties").TryGetProperty("name", out _), type);
        }
    }

    [Fact]
    public async Task Only_a_read_of_imported_records_says_that_they_are_imported()
    {
        var paths = (await DescribeUpdatesAsync()).GetProperty("paths");

        Assert.True(paths.GetProperty("/api/v1/links/{token}").GetProperty("get").GetProperty("x-eolent-imported").GetBoolean());
        Assert.False(paths.GetProperty("/api/v1/holds/{id}").GetProperty("get").TryGetProperty("x-eolent-imported", out _));
    }

    [Fact]
    public async Task An_error_status_declared_with_ProducesProblem_is_a_problem_response_of_the_operation()
    {
        var doc = await DescribeUpdatesAsync();

        var gone = doc.GetProperty("paths").GetProperty("/api/v1/links/{token}").GetProperty("get").GetProperty("responses").GetProperty("410");
        Assert.Equal("Open a link once; a used or unknown link is 410.", gone.GetProperty("description").GetString());
        Assert.Equal("#/components/schemas/Problem", gone.GetProperty("content").GetProperty("application/problem+json").GetProperty("schema").GetProperty("$ref").GetString());
    }

    [Fact]
    public async Task An_error_status_declared_with_a_type_keeps_the_schema_of_its_type_and_is_no_problem_response()
    {
        var doc = await DescribeUpdatesAsync();

        var conflict = doc.GetProperty("paths").GetProperty("/api/v1/holds/{id}").GetProperty("get").GetProperty("responses").GetProperty("409");
        var content = conflict.GetProperty("content");
        Assert.False(content.TryGetProperty("application/problem+json", out _));
        Assert.True(content.GetProperty("application/json").GetProperty("schema").GetProperty("properties").TryGetProperty("replacedBy", out _));
    }

    [Fact]
    public async Task A_declared_error_uses_the_description_given_for_its_status_not_the_summary()
    {
        var doc = await DescribeUpdatesAsync();

        var text = doc.GetProperty("paths").GetProperty("/api/v1/transfers").GetProperty("post").GetProperty("responses").GetProperty("422").GetProperty("description").GetString();
        Assert.Equal("Answers 422 when the hold cannot be moved. Also answered when the Idempotency-Key was used with a different request.", text);
    }

    [Fact]
    public async Task An_idempotent_operation_that_declares_its_own_422_names_both_causes()
    {
        var doc = await DescribeUpdatesAsync();

        var paths = doc.GetProperty("paths");
        var own = paths.GetProperty("/api/v1/delegations").GetProperty("post").GetProperty("responses").GetProperty("422").GetProperty("description").GetString();
        Assert.Equal("Create a delegation; answers 422 when the delegation is not valid. Also answered when the Idempotency-Key was used with a different request.", own);
        var typed = paths.GetProperty("/api/v1/holds").GetProperty("post").GetProperty("responses").GetProperty("422");
        Assert.Equal("Create a hold; a hold that cannot be created answers 422 with the reason. Also answered when the Idempotency-Key was used with a different request.", typed.GetProperty("description").GetString());
        Assert.True(typed.GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("properties").TryGetProperty("replacedBy", out _));
        Assert.False(typed.GetProperty("content").TryGetProperty("application/problem+json", out _));
        var plain = paths.GetProperty("/api/v1/orders").GetProperty("post").GetProperty("responses").GetProperty("422").GetProperty("description").GetString();
        Assert.Equal("The Idempotency-Key was used with a different request.", plain);
    }

    private sealed record PatchBody(string Name, string? Note);

    private sealed record HoldConflict(string ReplacedBy);

    [Fact]
    public async Task The_access_operation_is_described_under_the_module_that_owns_it()
    {
        using var host = await StartAsync("identity", null);

        var response = await host.GetTestClient().GetAsync(new Uri("/openapi/v1.json", UriKind.Relative));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var doc = JsonElement.Parse(await response.Content.ReadAsStringAsync());
        var operation = doc.GetProperty("paths").GetProperty("/api/v1/me/access").GetProperty("get");
        Assert.Equal("identityMeAccessGet", operation.GetProperty("operationId").GetString());
        Assert.Equal("identity", operation.GetProperty("tags")[0].GetString());
    }

    [Fact]
    public async Task A_host_without_the_identity_module_names_the_module_that_owns_the_access_operation_or_gets_no_description()
    {
        using var without = await StartAsync("shop", null);
        using var named = await StartAsync("shop", "shop");

        var refused = await without.GetTestClient().GetAsync(new Uri("/openapi/v1.json", UriKind.Relative));
        var described = await named.GetTestClient().GetAsync(new Uri("/openapi/v1.json", UriKind.Relative));

        Assert.Equal(HttpStatusCode.InternalServerError, refused.StatusCode);
        Assert.Equal(HttpStatusCode.OK, described.StatusCode);
        Assert.Contains("shopMeAccessGet", await described.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }
}

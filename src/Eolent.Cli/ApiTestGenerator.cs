using System;
using System.Collections.Generic;
using System.Linq;

namespace Eolent.Cli;

/// <summary>
/// The API tests of a generated module (plan SQ6): the module in a real pipeline (tenancy, test tokens, permissions, the data layer on the in-memory provider) with two tenants, an administrator in each and
/// a user of the first tenant with no grants. Every tenant-scoped entity gets a test that tenant B can neither read, list nor change a row of tenant A, one that a person without the permission is
/// refused, and, for a reference field, one that a row of another tenant is refused at the field's pointer. The referred rows are created first.
/// </summary>
internal static class ApiTestGenerator
{
    /// <summary>The module's test host, as a path relative to the module's folder, with its text. It is written once per module and never replaced: an application adds what its handlers need to it.</summary>
    public static (string Path, string Text) HostFile(string prefix, string module)
    {
        var ns = prefix + "." + module;
        return ($"../../tests/{ns}.Tests/{module}ApiHost.cs", HostText.Replace("@Ns@", ns, StringComparison.Ordinal).Replace("@Module@", module, StringComparison.Ordinal));
    }

    private const string HostText = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Net.Http;
        using System.Net.Http.Headers;
        using System.Text;
        using System.Text.Json;
        using System.Threading;
        using System.Threading.Tasks;
        using Eolent.Kernel.AspNetCore;
        using Eolent.Kernel.Authorization;
        using Eolent.Kernel.Data;
        using Eolent.Kernel.Modules;
        using Eolent.Kernel.RecordAccess;
        using Eolent.Kernel.Settings;
        using Eolent.Kernel.Tenants;
        using Eolent.Kernel.Testing;
        using @Ns@.Api;
        using Microsoft.AspNetCore.Builder;
        using Microsoft.AspNetCore.TestHost;
        using Microsoft.EntityFrameworkCore;
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.Logging;

        namespace @Ns@.Tests;

        /// <summary>
        /// The @Module@ module in a real pipeline: tenancy, authentication with test tokens, permissions, problem details, ETags, idempotency and the data layer on the in-memory provider. Two tenants, an
        /// administrator in each (every permission of the installed modules) and a user of tenant A with no grants. Register here what the module's handlers need beyond the kernel (another module it depends
        /// on, a service of the host): `eolent entity add` writes this file only when it is missing.
        /// </summary>
        public sealed class @Module@ApiHost : IAsyncDisposable
        {
            /// <summary>The first tenant.</summary>
            public static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

            /// <summary>The second tenant.</summary>
            public static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

            /// <summary>The administrator of tenant A.</summary>
            public static readonly Guid AdminA = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000aa");

            /// <summary>The administrator of tenant B.</summary>
            public static readonly Guid AdminB = Guid.Parse("bbbbbbbb-0000-4000-8000-0000000000bb");

            /// <summary>A user of tenant A with no role and no grant.</summary>
            public static readonly Guid NoRoleA = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000cc");

            private readonly WebApplication _app;
            private readonly TestTokenIssuer _issuer = new();

            private sealed class Context(DbContextOptions<Context> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
                : EolentDbContext(options, tenant, catalog, models);

            // The administrator belongs to one department, which is the sample department of the generated tests; any department counts as active.
            private sealed class Departments : IDepartmentMembership
            {
                public Task<IReadOnlyList<Guid>> ActiveDepartmentsOfAsync(Guid userId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>([Guid.Parse("11111111-1111-4111-8111-111111111111")]);

                public Task<bool> IsActiveAsync(Guid departmentId, CancellationToken cancellationToken) => Task.FromResult(true);
            }

            private sealed class Tenants : ITenantDirectory
            {
                private static readonly TenantInfo[] All = [new(TenantA, "alpha", TenantStatus.Active, "Alpha"), new(TenantB, "beta", TenantStatus.Active, "Beta")];

                public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(All.FirstOrDefault(t => t.Id == id));

                public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult(All.FirstOrDefault(t => t.Slug == slug));
            }

            /// <summary>Builds and starts the host.</summary>
            public @Module@ApiHost()
            {
                var builder = WebApplication.CreateBuilder();
                builder.WebHost.UseTestServer();
                builder.Logging.ClearProviders();
                builder.Services.AddEolent(modules => modules.AddModule(new @Module@Module()));
                builder.Services.AddEolentTenancy();
                builder.Services.AddSingleton<ITenantDirectory, Tenants>();
                builder.Services.AddEolentAuthorization();
                builder.Services.AddSingleton<IDepartmentMembership, Departments>();
                var grants = new InMemoryGrantStore();
                grants.Set(AdminA, TenantA, true);
                grants.Set(AdminB, TenantB, true);
                builder.Services.AddSingleton<IGrantStore>(grants);
                builder.Services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
                builder.Services.AddSingleton<ISettingStore, InMemorySettingStore>();
                builder.Services.AddEolentSettings();
                builder.Services.AddEolentListQueries();
                var database = Guid.NewGuid().ToString();
                builder.Services.AddEolentData<Context>((_, options) => options.UseInMemoryDatabase(database));
                builder.Services.AddEolentTestAuthentication(_issuer);
                _app = builder.Build();
                _app.UseEolentProblemDetails();
                _app.UseRouting();
                _app.UseAuthentication();
                _app.UseEolentAuthenticationCheck();
                _app.UseEolentTenancy();
                _app.UseEolentAuthorization();
                _app.MapEolent@Module@();
                _app.StartAsync().GetAwaiter().GetResult();
            }

            /// <summary>A client that sends the token of <paramref name="subject"/>, a user of <paramref name="tenant"/>.</summary>
            public HttpClient Client(Guid subject, Guid tenant)
            {
                var client = _app.GetTestClient();
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _issuer.Issue(new TestPrincipal("test", subject, tenant)));
                return client;
            }

            /// <summary>Adds rows in <paramref name="tenant"/> straight through the data layer (the tenant is stamped, the version set): rows a test needs before it calls the API.</summary>
            public async Task InTenantAsync(Guid tenant, Action<EolentDbContext> add)
            {
                ArgumentNullException.ThrowIfNull(add);
                using var scope = AmbientTenantContext.Use(tenant);
                using var system = AmbientRecordScope.UseSystem();
                await using var services = _app.Services.CreateAsyncScope();
                var context = services.ServiceProvider.GetRequiredService<EolentDbContext>();
                add(context);
                await context.SaveChangesAsync();
            }

            /// <summary>A JSON body.</summary>
            public static StringContent Json(object body, string contentType = "application/json") => new(JsonSerializer.Serialize(body), Encoding.UTF8, contentType);

            /// <summary>The JSON of a response.</summary>
            public static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
            {
                ArgumentNullException.ThrowIfNull(response);
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                return document.RootElement.Clone();
            }

            /// <inheritdoc />
            public async ValueTask DisposeAsync()
            {
                await _app.DisposeAsync();
                _issuer.Dispose();
            }
        }

        """;

    // Numbers of a series (--number): the next one of the tenant, and a series of its own in another tenant. A second record of a tenant is left out where the sample values are a key, and another tenant
    // where only the sample department's administrator can create one.
    private static string NumberTest(EntityDefinition entity)
    {
        if (entity.NumberField is not { } number || !entity.Create)
        {
            return string.Empty;
        }

        var steps = new List<(string Admin, string Tenant, string Number)> { ("AdminA", "TenantA", "000001") };
        if (entity.KeyField is null)
        {
            steps.Add(("AdminA", "TenantA", "000002"));
        }

        if (entity.Owned != "department")
        {
            steps.Add(("AdminB", "TenantB", "000001"));
        }

        var body = string.Concat(steps.Select((s, i) => $$"""

                    var id{{i}} = await CreateAsync(host, @Module@ApiHost.{{s.Admin}}, @Module@ApiHost.{{s.Tenant}});
                    using var client{{i}} = host.Client(@Module@ApiHost.{{s.Admin}}, @Module@ApiHost.{{s.Tenant}});
                    using var read{{i}} = await client{{i}}.GetAsync(new Uri($"/api/v1/@segment@/{id{{i}}}", UriKind.Relative));
                    Assert.Equal("{{s.Number}}", (await @Module@ApiHost.ReadAsync(read{{i}})).GetProperty("{{number.Wire}}").GetString());

            """));
        return $$"""

                [Fact]
                public async Task A_new_@entity@_takes_the_next_number_of_its_tenant()
                {
                    await using var host = new @Module@ApiHost();
            {{body.TrimEnd('\n')}}
                }

            """;
    }

    /// <summary>The API tests of one entity, with the template's markers (<c>@Entity@</c>, the operation blocks) still in it.</summary>
    public static string TestsFile(EntityDefinition entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var references = entity.Fields.Where(static f => f.Reference is not null).ToList();
        var targets = references.Select(static f => f.Reference!).Distinct(StringComparer.Ordinal).ToList();
        var adders = string.Concat(targets.Select(t => $$"""

                // A {{t}} of the tenant, added through the data layer: a row the @Entity@ can refer to.
                private static async Task<Guid> Add{{t}}Async(@Module@ApiHost host, Guid tenant)
                {
                    var id = Guid.CreateVersion7();
                    var now = DateTimeOffset.UtcNow;
                    await host.InTenantAsync(tenant, context => context.Set<{{t}}>().Add(new {{t}} { Id = id, {{EntityDefinition.NumberAssignment(t == entity.Name ? entity.NumberField?.Name : entity.ReferredNumbers.GetValueOrDefault(t))}}CreatedAt = now, UpdatedAt = now }));
                    return id;
                }

            """));
        // The referred rows are locals named after their field with a prefix no other local of the generated methods has (a field may be called tenant or client).
        static string Local(EntityField f) => "referred" + f.Name;
        // A server field is never in a request: the module writes it.
        string Body(string? foreign) => string.Join(", ", entity.ClientFields.Select(f => $"[\"{f.Wire}\"] = {(f.Reference is not null ? (foreign is not null && f == references[0] ? foreign : Local(f)) : f.Sample)}"));
        var referred = string.Concat(references.Select(static f => $"        var {Local(f)} = await Add{f.Reference}Async(host, tenant);\n"));
        var create = entity.Create
            ? $$"""
                // A @Entity@ of the tenant, created through the API by its administrator{{(references.Count > 0 ? " after the rows it refers to" : string.Empty)}}.
                private static async Task<Guid> CreateAsync(@Module@ApiHost host, Guid subject, Guid tenant)
                {
            {{referred}}        using var client = host.Client(subject, tenant);
                    using var response = await client.PostAsync(new Uri("/api/v1/@segment@", UriKind.Relative), @Module@ApiHost.Json(new Dictionary<string, object?> { {{Body(null)}} }));
                    Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                    return (await @Module@ApiHost.ReadAsync(response)).GetProperty("id").GetGuid();
                }
            """
            : $$"""
                // A @Entity@ of the tenant, added through the data layer (the entity has no create operation).
                private static async Task<Guid> CreateAsync(@Module@ApiHost host, Guid subject, Guid tenant)
                {
                    _ = subject;
                    var id = Guid.CreateVersion7();
                    var now = DateTimeOffset.UtcNow;
                    await host.InTenantAsync(tenant, context => context.Set<@Entity@>().Add(new @Entity@ { Id = id{{(entity.Display is { } text ? $", @Display@ = {text.Sample}" : string.Empty)}}, CreatedAt = now, UpdatedAt = now }));
                    return id;
                }
            """;
        var foreignTest = entity.Create && references.Count > 0
            ? $$"""

                [Fact]
                public async Task A_{{references[0].Wire}}_of_another_tenant_is_refused_at_its_pointer()
                {
                    await using var host = new @Module@ApiHost();
                    var tenant = @Module@ApiHost.TenantA;
                    var foreign = await Add{{references[0].Reference}}Async(host, @Module@ApiHost.TenantB);
            {{referred}}        using var client = host.Client(@Module@ApiHost.AdminA, tenant);
                    using var response = await client.PostAsync(new Uri("/api/v1/@segment@", UriKind.Relative), @Module@ApiHost.Json(new Dictionary<string, object?> { {{Body("foreign")}} }));
                    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                    var problem = await @Module@ApiHost.ReadAsync(response);
                    Assert.Equal("Eolent.Validation", problem.GetProperty("code").GetString());
                    Assert.Contains(problem.GetProperty("errors").EnumerateArray(), static e => e.GetProperty("pointer").GetString() == "/{{references[0].Wire}}");
                }

            """
            : string.Empty;
        // A secret never comes back, and the row holds something else than what was sent.
        var secrets = entity.Secrets;
        var secretTest = entity.Create && secrets.Count > 0
            ? $$"""

                [Fact]
                public async Task A_secret_of_a_@entity@_is_stored_protected_and_never_returned()
                {
                    await using var host = new @Module@ApiHost();
                    var tenant = @Module@ApiHost.TenantA;
            {{referred}}        using var client = host.Client(@Module@ApiHost.AdminA, tenant);
                    using var response = await client.PostAsync(new Uri("/api/v1/@segment@", UriKind.Relative), @Module@ApiHost.Json(new Dictionary<string, object?> { {{Body(null)}} }));
                    Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                    var created = await response.Content.ReadAsStringAsync();
                    var shown = await @Module@ApiHost.ReadAsync(response);
                    using var list = await client.GetAsync(new Uri("/api/v1/@segment@", UriKind.Relative));
                    var listed = await list.Content.ReadAsStringAsync();
            {{string.Concat(secrets.Select(static f => $"        Assert.True(shown.GetProperty(\"{f.Wire}IsSet\").GetBoolean());\n        Assert.False(shown.TryGetProperty(\"{f.Wire}\", out _));\n        Assert.DoesNotContain({f.Sample}, created, StringComparison.Ordinal);\n        Assert.DoesNotContain({f.Sample}, listed, StringComparison.Ordinal);\n"))}}        await host.InTenantAsync(tenant, context =>
                    {
                        var row = context.Set<@Entity@>().Single();
            {{string.Concat(secrets.Select(static f => $"            Assert.DoesNotContain({f.Sample}, row.{f.Name}, StringComparison.Ordinal);\n"))}}        });
                }

            """
            : string.Empty;
        // Three rows with the same name (numbered ones share the leading zeros of their numbers): a search has more matches than the page, so it must say where the next page starts (never cut without a nextCursor), in the default order and in a sort.
        var searchTest = entity.Create && !entity.Lookup && entity.Key is null && entity.Display is { } named
            ? $$"""

                [Fact]
                public async Task A_search_with_more_matches_than_the_limit_is_paged()
                {
                    await using var host = new @Module@ApiHost();
                    var expected = new List<Guid>();
                    for (var i = 0; i < 3; i++)
                    {
                        expected.Add(await CreateAsync(host, @Module@ApiHost.AdminA, @Module@ApiHost.TenantA));
                    }

                    using var client = host.Client(@Module@ApiHost.AdminA, @Module@ApiHost.TenantA);
                    var search = "/api/v1/@segment@?limit=2&includeTotal=true{{(EntityDefinition.CanSort(named) ? $"&sort={named.Wire}" : string.Empty)}}&q=" + Uri.EscapeDataString({{(named.Numbered ? "\"00000\"" : named.Sample)}});
                    using var first = await client.GetAsync(new Uri(search, UriKind.Relative));
                    Assert.Equal(HttpStatusCode.OK, first.StatusCode);
                    var page = await @Module@ApiHost.ReadAsync(first);
                    Assert.Equal(3, page.GetProperty("totalCount").GetInt32());
                    Assert.Equal(2, page.GetProperty("items").GetArrayLength());
                    using var second = await client.GetAsync(new Uri(search + "&cursor=" + Uri.EscapeDataString(page.GetProperty("nextCursor").GetString()!), UriKind.Relative));
                    Assert.Equal(HttpStatusCode.OK, second.StatusCode);
                    var rest = await @Module@ApiHost.ReadAsync(second);
                    var found = new List<Guid>();
                    foreach (var item in page.GetProperty("items").EnumerateArray())
                    {
                        found.Add(item.GetProperty("id").GetGuid());
                    }

                    foreach (var item in rest.GetProperty("items").EnumerateArray())
                    {
                        found.Add(item.GetProperty("id").GetGuid());
                    }

                    found.Sort();
                    expected.Sort();
                    Assert.Equal(expected, found);
                }

            """
            : string.Empty;
        var usings = (secretTest.Length > 0 ? "using System.Linq;\n" : string.Empty) + (entity.Update || entity.SoftDelete ? "using System.Net.Http;\n" : string.Empty) + "using System.Threading.Tasks;\n" + (entity.ClientFields.Any(static f => f.IsJson) ? "using Eolent.Kernel.Domain;\n" : string.Empty) + (targets.Count > 0 || !entity.Create || entity.Lookup || entity.Secrets.Count > 0 ? "using @Ns@.Domain;\n" : string.Empty);
        return $$"""
            using System;
            {{(entity.Create || entity.Update ? "using System.Collections.Generic;\n" : string.Empty)}}using System.Net;
            {{usings.TrimEnd('\n')}}

            namespace @Ns@.Tests;

            /// <summary>The operations of the @Entity@ over HTTP: a tenant sees and changes only its own rows, and a person without the permission is refused.</summary>
            public sealed class @Entity@ApiTests
            {
            {{create}}
            {{adders.TrimEnd('\n')}}

                [Fact]
                public async Task Tenant_B_can_neither_read_list_nor_change_a_@entity@_of_tenant_A()
                {
                    await using var host = new @Module@ApiHost();
                    var id = await CreateAsync(host, @Module@ApiHost.AdminA, @Module@ApiHost.TenantA);
                    var row = new Uri($"/api/v1/@segment@/{id}", UriKind.Relative);
                    using var a = host.Client(@Module@ApiHost.AdminA, @Module@ApiHost.TenantA);
                    using (var own = await a.GetAsync(row))
                    {
                        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
                    }

                    using var b = host.Client(@Module@ApiHost.AdminB, @Module@ApiHost.TenantB);
                    using (var read = await b.GetAsync(row))
                    {
                        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
                    }

                    using (var list = await b.GetAsync(new Uri("/api/v1/@segment@", UriKind.Relative)))
                    {
                        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
                        Assert.Equal(0, (await @Module@ApiHost.ReadAsync(list)).GetProperty("items").GetArrayLength());
                    }
            @UpdateBegin@

                    using (var change = new HttpRequestMessage(HttpMethod.Patch, row) { Content = @Module@ApiHost.Json(new Dictionary<string, object?>(), "application/merge-patch+json") })
                    {
                        change.Headers.TryAddWithoutValidation("If-Match", "*");
                        using var changed = await b.SendAsync(change);
                        Assert.Equal(HttpStatusCode.NotFound, changed.StatusCode);
                    }
            @UpdateEnd@
            @DeleteApiTest@
                }
            @SoftApiTest@

                [Fact]
                public async Task A_person_without_the_permission_is_refused()
                {
                    await using var host = new @Module@ApiHost();
                    using var client = host.Client(@Module@ApiHost.NoRoleA, @Module@ApiHost.TenantA);
                    using (var list = await client.GetAsync(new Uri("/api/v1/@segment@", UriKind.Relative)))
                    {
                        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
                    }
            @CreateBegin@

                    using var create = await client.PostAsync(new Uri("/api/v1/@segment@", UriKind.Relative), @Module@ApiHost.Json(new Dictionary<string, object?>()));
                    Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
            @CreateEnd@
                }
            {{NumberTest(entity).TrimEnd('\n')}}
            {{foreignTest.TrimEnd('\n')}}
            {{secretTest.TrimEnd('\n')}}
            {{searchTest.TrimEnd('\n')}}
            @LookupBegin@

                [Fact]
                public async Task The_list_sorts_by_sortOrder_and_pages_in_that_order()
                {
                    await using var host = new @Module@ApiHost();
                    var now = DateTimeOffset.UtcNow;
                    await host.InTenantAsync(@Module@ApiHost.TenantA, context =>
                    {
                        context.Set<@Entity@>().Add(new @Entity@ { Id = Guid.CreateVersion7(), Name = "Second", Code = "Second", SortOrder = 20, CreatedAt = now, UpdatedAt = now });
                        context.Set<@Entity@>().Add(new @Entity@ { Id = Guid.CreateVersion7(), Name = "First", Code = "First", SortOrder = 10, CreatedAt = now, UpdatedAt = now });
                    });
                    using var client = host.Client(@Module@ApiHost.AdminA, @Module@ApiHost.TenantA);
                    using var first = await client.GetAsync(new Uri("/api/v1/@segment@?sort=sortOrder&limit=1", UriKind.Relative));
                    Assert.Equal(HttpStatusCode.OK, first.StatusCode);
                    var page = await @Module@ApiHost.ReadAsync(first);
                    Assert.Equal("First", page.GetProperty("items")[0].GetProperty("name").GetString());
                    var cursor = Uri.EscapeDataString(page.GetProperty("nextCursor").GetString()!);
                    using var second = await client.GetAsync(new Uri($"/api/v1/@segment@?sort=sortOrder&limit=1&cursor={cursor}", UriKind.Relative));
                    Assert.Equal("Second", (await @Module@ApiHost.ReadAsync(second)).GetProperty("items")[0].GetProperty("name").GetString());
                }
            @LookupEnd@
            }

            """;
    }
}

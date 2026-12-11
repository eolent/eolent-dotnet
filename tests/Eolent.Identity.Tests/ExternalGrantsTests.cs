using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Api;
using Eolent.Identity.Application;
using Eolent.Identity.Domain;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Identity.Tests;

/// <summary>Grants from an external source (hub ADR 0016, spec/permissions.md section 2).</summary>
public sealed class ExternalGrantsTests : IAsyncDisposable
{
    private readonly FakePermissionService _service = new();
    private readonly IdentityHost _host;

    public ExternalGrantsTests()
    {
        _host = new IdentityHost(
            settings =>
            {
                settings["Identity:ExternalGrants:CheckUri"] = "https://perm.example/check?subject={subject}&resource={resource}&verb={verb}";
                settings["Identity:ExternalGrants:Mapping:0:Resource"] = "users";
                settings["Identity:ExternalGrants:Mapping:0:Verb"] = "view";
                settings["Identity:ExternalGrants:Mapping:0:Grants:0"] = "Identity.Users.Read";
            },
            services: services => services.AddSingleton<IExternalGrantSource>(_service));

        // The seeded reader signed in at the company's identity provider once: the permission service knows it by that issuer and subject.
        using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        using var scope = _host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IIdentityStore>();
        var reader = store.GetPrincipalAsync(IdentityHost.Reader, CancellationToken.None).GetAwaiter().GetResult()!;
        reader.Issuer = "https://idp.example";
        reader.Subject = "reader";
        scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private HttpClient Admin => _host.Client(IdentityHost.Admin);

    private static HttpRequestMessage Post(string url, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = IdentityHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return request;
    }

    [Fact]
    public async Task What_the_permission_service_allows_is_what_the_person_holds()
    {
        var reader = _host.Client(IdentityHost.Reader);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync("/api/v1/users")).StatusCode);
        _service.Allowed.TryAdd("reader|users|view", true);
        await Task.Delay(10);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/users")).StatusCode);
        _service.Allowed.Clear();
        await Task.Delay(10);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync("/api/v1/users")).StatusCode);
    }

    [Fact]
    public async Task The_report_of_the_mapping_shows_when_the_source_last_allowed_a_row()
    {
        var recorder = _host.Services.GetRequiredService<GroupMappingRecorder>();
        var reader = _host.Client(IdentityHost.Reader);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync("/api/v1/users")).StatusCode);
        await recorder.FlushAsync(CancellationToken.None);
        var row = await RowAsync(static r => r.Answers > 0);
        Assert.True(row.Answers >= 1);
        Assert.Null(row.LastAllowedAt);

        _service.Allowed.TryAdd("reader|users|view", true);
        await Task.Delay(10);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/users")).StatusCode);
        await recorder.FlushAsync(CancellationToken.None);
        row = await RowAsync(static r => r.LastAllowedAt is not null);
        Assert.NotNull(row.LastAllowedAt);
        Assert.Equal(["Identity.Users.Read"], row.Grants);
    }

    private async Task<ExternalGrantRowReport> RowAsync(Func<ExternalGrantRowReport, bool> ready)
    {
        var recorder = _host.Services.GetRequiredService<GroupMappingRecorder>();
        for (var attempt = 0; attempt < 50; attempt++)
        {
            using var scope = _host.Services.CreateScope();
            var report = await scope.ServiceProvider.GetRequiredService<GroupMappingReportService>().GetAsync(CancellationToken.None);
            var row = Assert.Single(report.ExternalGrants!);
            if (ready(row))
            {
                return row;
            }

            await recorder.FlushAsync(CancellationToken.None);
            await Task.Delay(100);
        }

        throw new TimeoutException("The report did not show the row.");
    }

    [Fact]
    public async Task A_permission_service_that_cannot_answer_is_a_503_never_a_pass()
    {
        _service.Allowed.TryAdd("reader|users|view", true);
        _service.Failing = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await _host.Client(IdentityHost.Reader).GetAsync("/api/v1/users")).StatusCode);
    }

    [Fact]
    public async Task The_administrator_stays_the_identity_modules_and_role_changes_answer_409_after_401_and_403()
    {
        Assert.Equal(HttpStatusCode.OK, (await Admin.GetAsync("/api/v1/roles")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Admin.SendAsync(Post("/api/v1/roles", new { name = "Clerk" }))).StatusCode);
        var roles = await IdentityHost.ReadAsync(await Admin.GetAsync("/api/v1/roles"));
        var admin = roles.GetProperty("items").EnumerateArray().First(static r => r.GetProperty("isAdministrator").GetBoolean()).GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.Conflict, (await Admin.SendAsync(Post("/api/v1/users", new { email = "x@alpha.example", roleIds = new[] { admin } }))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Admin.SendAsync(Post("/api/v1/users", new { email = "y@alpha.example" }))).StatusCode);

        // A caller without the operation's permission learns nothing of how the deployment keeps its grants.
        Assert.Equal(HttpStatusCode.Forbidden, (await _host.Client(IdentityHost.Nobody).SendAsync(Post("/api/v1/roles", new { name = "Clerk" }))).StatusCode);
    }

    [Fact]
    public async Task A_principal_that_is_not_a_user_keeps_the_identity_modules_grants()
    {
        using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        var agent = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        using (var scope = _host.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IIdentityStore>();
            var role = new Role { Id = Guid.CreateVersion7(), Name = "Agents", NormalizedName = "agents", CreatedAt = now, UpdatedAt = now };
            store.AddPrincipal(new Principal { Id = agent, Kind = "agent", Email = "agent@alpha.example", Status = PrincipalStatus.Active, CreatedAt = now, UpdatedAt = now });
            store.AddRole(role);
            store.AddGrant(new RoleGrant { Id = Guid.CreateVersion7(), RoleId = role.Id, Permission = "Identity.Users.Read", CreatedAt = now });
            store.AddAssignment(new RoleAssignment { Id = Guid.CreateVersion7(), PrincipalId = agent, RoleId = role.Id, CreatedAt = now });
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        using var read = _host.Services.CreateScope();
        var grants = await read.ServiceProvider.GetRequiredService<IGrantStore>().GetGrantsAsync(agent, ConformanceFixture.TenantA, CancellationToken.None);
        Assert.Contains("Identity.Users.Read", grants.Permissions);
    }

    [Fact]
    public void A_mapping_that_names_an_unknown_permission_or_the_wrong_scope_is_reported_at_startup()
    {
        var options = new ExternalGrantOptions { CheckUri = "https://perm.example/check?subject={subject}&resource={resource}&verb={verb}" };
        var unknown = new ExternalGrantMapping { Resource = "users", Verb = "view" };
        unknown.Grants.Add("Nope.Nope.Read");
        var wrongScope = new ExternalGrantMapping { Resource = "ops", Verb = "edit", Scope = "host" };
        wrongScope.Grants.Add("Identity.Users.Read");
        options.Mapping.Add(unknown);
        options.Mapping.Add(wrongScope);
        var problems = ExternalGrantChecks.Problems(options, _host.Services.GetRequiredService<IPermissionCatalog>());
        Assert.Equal(2, problems.Count);
        Assert.Contains(problems, static p => p.Contains("Nope.Nope.Read", StringComparison.Ordinal));

        // A check URI that does not name the person, or the question when there are several, answers everyone alike.
        options.CheckUri = "https://perm.example/check";
        var placeholders = ExternalGrantChecks.Problems(options, _host.Services.GetRequiredService<IPermissionCatalog>());
        Assert.Contains(placeholders, static p => p.Contains("{subject}", StringComparison.Ordinal));
        Assert.Contains(placeholders, static p => p.Contains("{resource}", StringComparison.Ordinal));

        // A mapping without a check URI does nothing: reported, not ignored.
        options.CheckUri = null;
        Assert.Contains("CheckUri is empty", Assert.Single(ExternalGrantChecks.Problems(options, _host.Services.GetRequiredService<IPermissionCatalog>())), StringComparison.Ordinal);
    }

    private sealed class FakePermissionService : IExternalGrantSource
    {
        public ConcurrentDictionary<string, bool> Allowed { get; } = new();

        public volatile bool Failing;

        public Task<IReadOnlySet<ExternalCheck>> AllowedAsync(ExternalSubject subject, IReadOnlyCollection<ExternalCheck> checks, CancellationToken cancellationToken)
            => Failing
                ? throw new ExternalGrantsUnavailableException("failing on purpose")
                : Task.FromResult<IReadOnlySet<ExternalCheck>>(checks.Where(c => Allowed.ContainsKey($"{subject.Subject}|{c.Resource}|{c.Verb}")).ToHashSet());
    }
}

/// <summary>The HTTP source: only a 2xx answer with a boolean at the pointer counts.</summary>
public sealed class HttpExternalGrantSourceTests
{
    private static readonly ExternalCheck View = new("users", "view");

    private static HttpExternalGrantSource Source(HttpStatusCode status, string body, List<Uri>? asked = null)
    {
        var options = new IdentityOptions { ExternalGrants = new ExternalGrantOptions { CheckUri = "https://perm.example/check?subject={subject}&tenant={tenant}&resource={resource}&verb={verb}" } };
        return new HttpExternalGrantSource(new HttpClient(new Stub(status, body, asked)), options);
    }

    [Fact]
    public async Task A_2xx_answer_with_a_boolean_decides_and_the_placeholders_are_escaped()
    {
        var asked = new List<Uri>();
        var tenant = Guid.Parse("6b1f0f7e-0000-4000-8000-000000000001");
        var passed = await Source(HttpStatusCode.OK, """{"allowed":true}""", asked).AllowedAsync(new ExternalSubject("https://idp.example", "a b", tenant), [View], CancellationToken.None);
        Assert.Contains(View, passed);
        Assert.Equal("https://perm.example/check?subject=a%20b&tenant=6b1f0f7e-0000-4000-8000-000000000001&resource=users&verb=view", Assert.Single(asked).AbsoluteUri);
        Assert.Empty(await Source(HttpStatusCode.OK, """{"allowed":false}""").AllowedAsync(new ExternalSubject("i", "s", null), [View], CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, """{"allowed":true}""")]
    [InlineData(HttpStatusCode.OK, """{"allowed":"yes"}""")]
    [InlineData(HttpStatusCode.OK, "not json")]
    public async Task Anything_else_is_unavailable(HttpStatusCode status, string body)
        => await Assert.ThrowsAsync<ExternalGrantsUnavailableException>(() => Source(status, body).AllowedAsync(new ExternalSubject("i", "s", null), [View], CancellationToken.None));

    [Fact]
    public async Task A_broken_connection_is_unavailable_too()
    {
        var options = new IdentityOptions { ExternalGrants = new ExternalGrantOptions { CheckUri = "https://perm.example/check?subject={subject}" } };
        var source = new HttpExternalGrantSource(new HttpClient(new Broken()), options);
        await Assert.ThrowsAsync<ExternalGrantsUnavailableException>(() => source.AllowedAsync(new ExternalSubject("i", "s", null), [View], CancellationToken.None));
    }

    private sealed class Broken : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream()) });
    }

    private sealed class BrokenStream : System.IO.MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new System.IO.IOException("broken on purpose");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new System.IO.IOException("broken on purpose");

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw new System.IO.IOException("broken on purpose");
    }

    private sealed class Stub(HttpStatusCode status, string body, List<Uri>? asked) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            asked?.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}

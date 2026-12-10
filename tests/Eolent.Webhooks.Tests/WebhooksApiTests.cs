using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Events;
using Eolent.Kernel.Http;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Webhooks.Api;
using Eolent.Webhooks.Domain;
using Eolent.Webhooks.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StandardWebhooks;

namespace Eolent.Webhooks.Tests;

/// <summary>The subscriptions and deliveries of the webhooks module through the real pipeline (spec/events.md section 9), the fan-out from the outbox, and the signature checked by an existing Standard Webhooks library.</summary>
public sealed class WebhooksApiTests : IAsyncLifetime, IDisposable
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000a1");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-0000000000b2");
    private static readonly Guid Admin = Guid.Parse("11111111-0000-4000-8000-000000000001");
    private static readonly Guid AdminB = Guid.Parse("11111111-0000-4000-8000-000000000002");
    private static readonly Guid Operator = Guid.Parse("33333333-0000-4000-8000-000000000001");
    private static readonly string[] Created = ["shop.order.created"];
    private static readonly string[] Orders = ["shop.order.*"];
    private readonly string _keys = Path.Combine(Path.GetTempPath(), "eolent-webhooks-keys-" + Guid.NewGuid().ToString("N"));
    private readonly string _database = Guid.NewGuid().ToString();
    private readonly Capture _log = new();
    private IHost _host = null!;

    private sealed class Capture : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Enqueue(formatter(state, exception) + " " + exception);

        public void Dispose()
        {
        }
    }

    private sealed class Json(string json, string name) : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(json, name, options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private sealed class TestContext(DbContextOptions<TestContext> options, ITenantContext tenant, IModuleCatalog? catalog = null, IEnumerable<IModuleModel>? models = null)
        : EolentDbContext(options, tenant, catalog, models);

    private sealed class Directory : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(new TenantInfo(id, "t", TenantStatus.Active));

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    private sealed class Resolver : IHostAddressResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
            => Task.FromResult(IPAddress.TryParse(host, out var literal) ? [literal] : host == "internal.example.com" ? [IPAddress.Parse("10.0.0.7")] : new[] { IPAddress.Parse("93.184.215.14") });
    }

    private const string AuditManifest = """
        { "manifestVersion": "0.2", "name": "audit", "version": "0.1.0",
          "entities": [{ "name": "AuditEntry", "auditing": false }, { "name": "HostAuditEntry", "tenancy": "none", "auditing": false }],
          "events": [
            { "name": "audit.entry.recorded", "direction": "publishes", "entity": "AuditEntry" },
            { "name": "audit.host-entry.recorded", "direction": "publishes", "entity": "HostAuditEntry" } ] }
        """;

    public async Task InitializeAsync()
    {
        var grants = new InMemoryGrantStore();
        grants.Set(Admin, TenantA, false, "Webhooks.Subscriptions.Manage");
        grants.Set(AdminB, TenantB, false, "Webhooks.Subscriptions.Manage");
        grants.Set(Operator, null, false, "Webhooks.HostSubscriptions.Manage");
        _host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_log));
                services.AddRouting();
                services.AddEolent(b => b.AddModule(new WebhooksModule()).AddModule(new Json(AuditManifest, "audit")));
                services.AddEolentTenancy();
                services.AddEolentAuthorization();
                services.AddEolentListQueries();
                services.AddEolentDataProtection(new EolentDataProtectionOptions { ApplicationName = "webhooks-tests", KeysPath = _keys });
                services.AddSingleton<IHostAddressResolver, Resolver>();
                services.AddSingleton<ITenantDirectory, Directory>();
                services.AddSingleton<IGrantStore>(grants);
                services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
                services.AddEolentData<TestContext>((_, options) => options.UseInMemoryDatabase(_database));
                services.AddEolentAudit();

                // The dispatcher needs a relational database (conditional updates); its tests run on PostgreSQL and SQL Server.
                services.RemoveAll<IHostedService>();
            })
            .Configure(app =>
            {
                app.UseEolentProblemDetails();
                app.Use(async (context, next) =>
                {
                    if (context.Request.Headers.TryGetValue("X-Test-Sub", out var sub))
                    {
                        var claims = new List<Claim> { new(EolentClaims.Subject, sub.ToString()) };
                        if (context.Request.Headers.TryGetValue("X-Test-Tenant", out var tenant))
                        {
                            claims.Add(new Claim(EolentClaims.Tenant, tenant.ToString()));
                        }

                        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
                    }

                    await next(context);
                });
                app.UseRouting();
                app.UseEolentAuthenticationCheck();
                app.UseEolentTenancy();
                app.UseEolentAuthorization();
                app.UseEndpoints(static endpoints => endpoints.MapEolentWebhooks());
            }))
            .StartAsync();
    }

    public void Dispose() => _log.Dispose();

    public async Task DisposeAsync()
    {
        _host.Dispose();
        await Task.Yield();
        if (System.IO.Directory.Exists(_keys))
        {
            System.IO.Directory.Delete(_keys, recursive: true);
        }
    }

    private async Task<(HttpStatusCode Status, string Text, HttpResponseMessage Response)> Send(HttpMethod method, string path, Guid sub, Guid? tenant = null, object? body = null, bool host = false, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-Test-Sub", sub.ToString());
        if (!host)
        {
            request.Headers.Add("X-Test-Tenant", (tenant ?? TenantA).ToString());
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        var response = await _host.GetTestClient().SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }

    private static JsonElement Parse(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private Task<(HttpStatusCode Status, string Text, HttpResponseMessage Response)> Subscribe(Guid sub = default, Guid? tenant = null, string url = "https://receiver.example.com/hooks", params string[] types)
        => Send(HttpMethod.Post, "/api/v1/webhook-subscriptions", sub == default ? Admin : sub, tenant, new { url, eventTypes = types.Length == 0 ? Orders : types });

    [Fact]
    public async Task The_secret_is_shown_once_at_creation_and_never_in_a_read()
    {
        var created = await Subscribe();
        var body = Parse(created.Text);
        var secret = body.GetProperty("secret").GetString()!;
        var id = body.GetProperty("id").GetString();

        var read = await Send(HttpMethod.Get, "/api/v1/webhook-subscriptions/" + id, Admin);
        var list = await Send(HttpMethod.Get, "/api/v1/webhook-subscriptions", Admin);

        Assert.Equal(HttpStatusCode.Created, created.Status);
        Assert.Matches("^whsec_[A-Za-z0-9+/=]+$", secret);
        Assert.Equal(32, Convert.FromBase64String(secret["whsec_".Length..]).Length);
        Assert.Equal(HttpStatusCode.OK, read.Status);
        Assert.False(Parse(read.Text).TryGetProperty("secret", out _));
        Assert.True(Parse(read.Text).TryGetProperty("secretSetAt", out _));
        Assert.DoesNotContain(secret, read.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, list.Text, StringComparison.Ordinal);
        await using var scope = _host.Services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<TestContext>().Set<WebhookSubscription>().IgnoreQueryFilters().SingleAsync(s => s.Id == Guid.Parse(id!));
        Assert.DoesNotContain(secret["whsec_".Length..], row.Secret, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_secret_is_in_no_list_audit_entry_event_or_log_and_rotation_keeps_the_previous_one()
    {
        var created = Parse((await Subscribe()).Text);
        var id = created.GetProperty("id").GetGuid();
        var rotated = Parse((await Send(HttpMethod.Post, $"/api/v1/webhook-subscriptions/{id}/actions/rotate-secret", Admin)).Text);
        string[] secrets = [created.GetProperty("secret").GetString()!, rotated.GetProperty("secret").GetString()!];
        var list = (await Send(HttpMethod.Get, "/api/v1/webhook-subscriptions", Admin)).Text;

        await using var scope = _host.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TestContext>();
        var row = await context.Set<WebhookSubscription>().IgnoreQueryFilters().SingleAsync(s => s.Id == id);
        var records = scope.ServiceProvider.GetRequiredService<RecordSecret>();
        Assert.Equal(secrets[1], records.Reveal(WebhookSecrets.Current(host: false), id, row.Secret));
        Assert.Equal(secrets[0], records.Reveal(WebhookSecrets.Previous(host: false), id, row.PreviousSecret!));
        Assert.Null(records.Reveal(WebhookSecrets.Previous(host: false), id, row.Secret));
        var events = string.Join('\n', await context.Outbox.AsNoTracking().Select(static r => r.Json).ToListAsync());
        Assert.Contains("redacted", events, StringComparison.Ordinal);
        var logs = string.Join('\n', _log.Lines);
        foreach (var text in secrets.Append(row.Secret).Append(row.PreviousSecret!).Select(static s => s.Replace("whsec_", string.Empty, StringComparison.Ordinal)))
        {
            Assert.DoesNotContain(text, list, StringComparison.Ordinal);
            Assert.DoesNotContain(text, events, StringComparison.Ordinal);
            Assert.DoesNotContain(text, logs, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("https://internal.example.com/hooks")]
    [InlineData("https://127.0.0.1/hooks")]
    [InlineData("http://receiver.example.com/hooks")]
    [InlineData("not an address")]
    public async Task A_private_plain_or_malformed_address_is_refused(string url)
    {
        var refused = await Subscribe(url: url);

        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Equal("Eolent.Validation", Parse(refused.Text).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("Shop.Order")]
    [InlineData("shop.*.created")]
    [InlineData("*")]
    public async Task An_event_type_that_is_neither_a_type_nor_a_prefix_is_refused(string type)
        => Assert.Equal(HttpStatusCode.BadRequest, (await Subscribe(types: type)).Status);

    [Fact]
    public async Task A_change_needs_the_current_version_and_rotation_returns_a_new_secret_once()
    {
        var created = Parse((await Subscribe()).Text);
        var id = created.GetProperty("id").GetString();
        var version = created.GetProperty("version").GetString();

        var missing = await Send(HttpMethod.Patch, "/api/v1/webhook-subscriptions/" + id, Admin, body: new { active = false });
        var stale = await Send(HttpMethod.Patch, "/api/v1/webhook-subscriptions/" + id, Admin, body: new { active = false }, ifMatch: "\"other\"");
        var changed = await Send(HttpMethod.Patch, "/api/v1/webhook-subscriptions/" + id, Admin, body: new { active = false, eventTypes = Created }, ifMatch: $"\"{version}\"");
        var rotated = await Send(HttpMethod.Post, $"/api/v1/webhook-subscriptions/{id}/actions/rotate-secret", Admin);

        Assert.Equal((HttpStatusCode)428, missing.Status);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.Status);
        Assert.Equal(HttpStatusCode.OK, changed.Status);
        Assert.False(Parse(changed.Text).GetProperty("active").GetBoolean());
        Assert.Equal(["shop.order.created"], Parse(changed.Text).GetProperty("eventTypes").EnumerateArray().Select(static e => e.GetString()));
        Assert.Equal(HttpStatusCode.OK, rotated.Status);
        Assert.NotEqual(created.GetProperty("secret").GetString(), Parse(rotated.Text).GetProperty("secret").GetString());
    }

    [Fact]
    public async Task Another_tenant_and_the_host_never_see_a_tenants_subscription_and_an_unknown_action_is_404()
    {
        var id = Parse((await Subscribe()).Text).GetProperty("id").GetString();

        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "/api/v1/webhook-subscriptions/" + id, AdminB, TenantB)).Status);
        Assert.DoesNotContain(id!, (await Send(HttpMethod.Get, "/api/v1/webhook-subscriptions", AdminB, TenantB)).Text, StringComparison.Ordinal);
        Assert.DoesNotContain(id!, (await Send(HttpMethod.Get, "/api/v1/host-webhook-subscriptions", Operator, host: true)).Text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/api/v1/webhook-subscriptions/{id}/actions/resend", Admin)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/api/v1/webhook-deliveries/{Guid.NewGuid()}/actions/resend", Admin)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/api/v1/host-webhook-subscriptions", Admin)).Status);
    }

    [Fact]
    public async Task The_outbox_sink_writes_one_delivery_per_matching_subscription_of_the_events_tenant_and_none_twice()
    {
        var mine = Parse((await Subscribe(types: "shop.order.*")).Text).GetProperty("id").GetGuid();
        var other = Parse((await Subscribe(types: "billing.*")).Text).GetProperty("id").GetGuid();
        var theirs = Parse((await Subscribe(AdminB, TenantB, types: "shop.order.created")).Text).GetProperty("id").GetGuid();
        var hostSub = Parse((await Send(HttpMethod.Post, "/api/v1/host-webhook-subscriptions", Operator, body: new { url = "https://receiver.example.com/host", eventTypes = Orders }, host: true)).Text).GetProperty("id").GetGuid();
        var envelope = new EventEnvelope
        {
            Id = Guid.CreateVersion7(),
            Source = "urn:eolent:module:shop",
            Type = "shop.order.created",
            Time = DateTimeOffset.UtcNow,
            Subject = "order-1",
            Data = JsonDocument.Parse("""{"number":"2026-1"}""").RootElement.Clone(),
            TenantId = TenantA,
            TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
            ActorType = ActorType.System,
        };

        foreach (var _ in new[] { 1, 2 })
        {
            using var ambient = AmbientTenantContext.Use(TenantA);
            await using var scope = _host.Services.CreateAsyncScope();
            var sink = scope.ServiceProvider.GetServices<Eolent.Kernel.Outbox.IEventSubscriber>().OfType<WebhookFanOut>().Single();
            await sink.HandleAsync(envelope, CancellationToken.None);
        }

        var deliveries = Parse((await Send(HttpMethod.Get, "/api/v1/webhook-deliveries", Admin)).Text).GetProperty("items").EnumerateArray().ToList();
        var delivery = Assert.Single(deliveries);
        Assert.Equal(mine, delivery.GetProperty("subscriptionId").GetGuid());
        Assert.Equal(envelope.Id, delivery.GetProperty("eventId").GetGuid());
        Assert.Equal("pending", delivery.GetProperty("status").GetString());
        Assert.Empty(Parse((await Send(HttpMethod.Get, "/api/v1/webhook-deliveries", AdminB, TenantB)).Text).GetProperty("items").EnumerateArray());
        Assert.Empty(Parse((await Send(HttpMethod.Get, "/api/v1/host-webhook-deliveries", Operator, host: true)).Text).GetProperty("items").EnumerateArray());
        Assert.Single(Parse((await Send(HttpMethod.Get, $"/api/v1/webhook-deliveries?filter[subscriptionId]={mine}", Admin)).Text).GetProperty("items").EnumerateArray());
        Assert.Empty(Parse((await Send(HttpMethod.Get, $"/api/v1/webhook-deliveries?filter[subscriptionId]={other}", Admin)).Text).GetProperty("items").EnumerateArray());
        Assert.NotEqual(theirs, hostSub);

        var resent = await Send(HttpMethod.Post, $"/api/v1/webhook-deliveries/{delivery.GetProperty("id").GetString()}/actions/resend", Admin);
        Assert.Equal(HttpStatusCode.Accepted, resent.Status);
    }

    [Fact]
    public void The_signature_verifies_with_a_standard_webhooks_library_and_a_rotation_carries_both_signatures_current_first()
    {
        var current = "whsec_" + Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var previous = "whsec_" + Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var id = Guid.CreateVersion7().ToString();
        var now = DateTimeOffset.UtcNow;
        const string body = """{"specversion":"1.0","id":"x","type":"shop.order.created"}""";
        var headers = new HeaderDictionary
        {
            ["webhook-id"] = id,
            ["webhook-timestamp"] = now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["webhook-signature"] = WebhookTransport.Sign([current, previous], id, now.ToUnixTimeSeconds(), body),
        };

        // The current secret's signature comes first, so a receiver on the new secret verifies with this library. The library looks only at the first signature of the header (the Standard
        // Webhooks specification allows several), so a receiver still on the previous secret needs a verifier that checks each one: the second signature is the previous secret's.
        new StandardWebhook(current, WebhookConfigurationOptions.StandardWebhooks).Verify(body, headers);
        var second = headers["webhook-signature"].ToString().Split(' ')[1];
        var previousOnly = new HeaderDictionary { ["webhook-id"] = id, ["webhook-timestamp"] = headers["webhook-timestamp"], ["webhook-signature"] = second };
        new StandardWebhook(previous, WebhookConfigurationOptions.StandardWebhooks).Verify(body, previousOnly);
        var stranger = "whsec_" + Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        Assert.ThrowsAny<Exception>(() => new StandardWebhook(stranger, WebhookConfigurationOptions.StandardWebhooks).Verify(body, headers));
        Assert.ThrowsAny<Exception>(() => new StandardWebhook(current, WebhookConfigurationOptions.StandardWebhooks).Verify(body + " ", headers));
    }

    [Theory]
    [InlineData("shop.order.created", "shop.order.created", true)]
    [InlineData("shop.order.*", "shop.order.created", true)]
    [InlineData("shop.*", "shop.order.created", true)]
    [InlineData("shop.*", "shopping.order.created", false)]
    [InlineData("shop.order.created", "shop.order.updated", false)]
    public void Event_types_match_exactly_or_by_prefix(string pattern, string type, bool matches)
        => Assert.Equal(matches, WebhookEventTypes.Matches([pattern], type));
}

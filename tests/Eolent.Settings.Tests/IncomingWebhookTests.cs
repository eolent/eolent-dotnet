using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Settings.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Settings.Tests;

/// <summary>The incoming-webhook helper of the kernel (spec/events.md section 10): body limit, tenant from the endpoint, signature on the raw bytes, one effect per event id.</summary>
public sealed class IncomingWebhookTests : IAsyncLifetime
{
    private const string Secret = "Shop.Gateway.WebhookSecret";
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000a1");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-0000000000b2");
    private readonly string _keys = Path.Combine(Path.GetTempPath(), "eolent-incoming-keys-" + Guid.NewGuid().ToString("N"));
    private readonly string _database = Guid.NewGuid().ToString();
    private readonly string _standardSecret = "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
    private readonly string _hmacSecret = "gateway-key-" + Guid.NewGuid().ToString("N");
    private IHost _host = null!;

    /// <summary>What a notification leaves behind.</summary>
    public sealed class Ping : ITenantScoped
    {
        public Guid Id { get; set; } = Guid.CreateVersion7();

        public Guid TenantId { get; set; }

        public string Marker { get; set; } = string.Empty;
    }

    private sealed class Shop : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(
            """
            { "manifestVersion": "0.2", "name": "shop", "version": "0.1.0",
              "settings": [{ "name": "Shop.Gateway.WebhookSecret", "valueType": "secret", "scope": "tenant" }],
              "entities": [{ "name": "Ping", "auditing": false }] }
            """,
            "shop",
            options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    // Stages one row named by the subject for each inbound message, so a test can count the effects.
    private sealed class PingMailHandler(TestContext context) : Eolent.Kernel.Mail.IInboundMailHandler
    {
        public Task HandleAsync(Eolent.Kernel.Mail.InboundMailMessage message, CancellationToken cancellationToken)
        {
            context.Pings.Add(new Ping { Marker = message.Subject });
            return Task.CompletedTask;
        }
    }

    private sealed class Registrations : IIncomingWebhookRegistrations
    {
        public Task<Guid?> FindTenantAsync(string endpoint, string segment, CancellationToken cancellationToken)
            => Task.FromResult<Guid?>(segment switch { "alpha" => TenantA, "beta" => TenantB, _ => null });
    }

    private sealed class TestContext(DbContextOptions<TestContext> options, ITenantContext tenant, IModuleCatalog? catalog = null, IEnumerable<IModuleModel>? models = null)
        : EolentDbContext(options, tenant, catalog, models)
    {
        public DbSet<Ping> Pings => Set<Ping>();
    }

    public async Task InitializeAsync()
    {
        _host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddRouting();
                services.AddEolent(b => b.AddModule(new SettingsModule()).AddModule(new Shop()));
                services.AddEolentTenancy();
                services.AddEolentAuthorization();
                services.AddEolentSettings();
                services.AddEolentDataProtection(new EolentDataProtectionOptions { ApplicationName = "incoming-tests", KeysPath = _keys });
                services.AddSingleton<ITenantDirectory, Directory>();
                services.AddSingleton<IGrantStore, InMemoryGrantStore>();
                services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
                services.AddSingleton<IIncomingWebhookRegistrations, Registrations>();
                services.AddScoped<Eolent.Kernel.Mail.IInboundMailHandler, PingMailHandler>();
                services.AddEolentData<TestContext>((_, options) => options.UseInMemoryDatabase(_database));
            })
            .Configure(app =>
            {
                app.UseEolentProblemDetails();
                app.UseRouting();
                app.UseEolentAuthenticationCheck();
                app.UseEolentTenancy();
                app.UseEolentAuthorization();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapEolentIncomingWebhook("/hooks/gateway/{registration}", "shop-gateway", static o =>
                    {
                        o.TenantRouteParameter = "registration";
                        o.SecretSetting = Secret;
                        o.ProcessingErrorCode = "Shop.Gateway.Processing";
                        o.MaxBodyBytes = 4096;
                    }, HandleAsync);
                    endpoints.MapEolentInboundMail("/hooks/mail", "shop-mail", new NeutralInboundMailAdapter(), static o =>
                    {
                        o.BoundTenant = static _ => TenantA;
                        o.SecretSetting = Secret;
                        o.ProcessingErrorCode = "Shop.Gateway.Processing";
                    });
                    endpoints.MapEolentIncomingWebhook("/hooks/basic", "shop-basic", static o =>
                    {
                        o.BoundTenant = static _ => TenantA;
                        o.SecretSetting = Secret;
                        o.ProcessingErrorCode = "Shop.Gateway.Processing";
                        o.BasicUser = "sender";
                        o.EventIdJsonPath = "event.id";
                    }, HandleAsync);
                    endpoints.MapEolentIncomingWebhook("/hooks/legacy", "shop-legacy", static o =>
                    {
                        o.BoundTenant = static _ => TenantA;
                        o.SecretSetting = Secret;
                        o.ProcessingErrorCode = "Shop.Gateway.Processing";
                        o.Hmac = new IncomingHmacScheme { Header = "X-Signature", Prefix = "sha256=", TimestampHeader = "X-Timestamp" };
                        o.EventIdJsonPath = "event.id";
                    }, HandleAsync);
                });
            }))
            .StartAsync();

        foreach (var (tenant, secret) in new[] { (TenantA, _standardSecret), (TenantB, "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))) })
        {
            using var ambient = AmbientTenantContext.Use(tenant);
            await using var scope = _host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ISettings>().SetAsync(Secret, SettingLevel.Tenant, secret, new SettingContext(tenant));
        }
    }

    public async Task DisposeAsync()
    {
        _host.Dispose();
        await Task.Yield();
        if (System.IO.Directory.Exists(_keys))
        {
            System.IO.Directory.Delete(_keys, recursive: true);
        }
    }

    private sealed class Directory : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(new TenantInfo(id, "t", TenantStatus.Active));

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    // The handler of the tests: a marker "fail" throws, anything else becomes one row in the endpoint's tenant. The tenant named in the body is a decoy.
    private static async Task<IResult> HandleAsync(IncomingWebhook hook, IServiceProvider services, CancellationToken cancellationToken)
    {
        using var json = hook.ReadJson();
        var marker = json.RootElement.GetProperty("data").GetProperty("marker").GetString()!;
        if (marker.StartsWith("fail", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("the handler failed");
        }

        services.GetRequiredService<TestContext>().Pings.Add(new Ping { Marker = marker });
        if (marker.StartsWith("reject", StringComparison.Ordinal))
        {
            // Saved nothing itself and answers a failure: the helper commits nothing, so the row is not written.
            return Results.StatusCode(StatusCodes.Status422UnprocessableEntity);
        }

        await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken);
        return marker.StartsWith("big", StringComparison.Ordinal)
            ? Results.Text(new string('x', 300 * 1024))
            : Results.Json(new { received = hook.EventId, tenant = hook.TenantId });
    }

    private static string Body(string marker, Guid? decoy = null) => "{\"type\":\"shop.payment\",\"event\":{\"id\":\"" + marker + "\"},\"data\":{\"marker\":\"" + marker + "\",\"tenantId\":\"" + (decoy ?? TenantB) + "\"}}";

    private static Dictionary<string, string> Standard(string secret, string id, string body, long? timestamp = null)
    {
        var at = (timestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var key = Convert.FromBase64String(secret["whsec_".Length..]);
        var signature = Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{id}.{at}.{body}")));
        return new() { ["webhook-id"] = id, ["webhook-timestamp"] = at, ["webhook-signature"] = "v1," + signature };
    }

    private async Task<(HttpStatusCode Status, string Text)> Send(string path, string body, Dictionary<string, string> headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        var response = await _host.GetTestClient().SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<List<Ping>> PingsAsync(string marker)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TestContext>().Pings.IgnoreQueryFilters().Where(p => p.Marker == marker).ToListAsync();
    }

    private static (string? Code, string? Title) Problem(string text)
    {
        using var json = System.Text.Json.JsonDocument.Parse(text);
        return (json.RootElement.GetProperty("code").GetString(), json.RootElement.GetProperty("title").GetString());
    }

    private static string NewMarker() => "m-" + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task A_verified_notification_has_its_effect_in_the_endpoints_tenant_whatever_the_body_names()
    {
        var marker = NewMarker();
        var body = Body(marker);

        var response = await Send("/hooks/gateway/alpha", body, Standard(_standardSecret, Guid.NewGuid().ToString(), body));

        Assert.Equal(HttpStatusCode.OK, response.Status);
        var ping = Assert.Single(await PingsAsync(marker));
        Assert.Equal(TenantA, ping.TenantId);
    }

    [Fact]
    public async Task The_same_event_id_twice_has_one_effect_and_the_repeat_gets_the_first_answer()
    {
        var marker = NewMarker();
        var body = Body(marker);
        var id = Guid.NewGuid().ToString();

        var first = await Send("/hooks/gateway/alpha", body, Standard(_standardSecret, id, body));
        var again = await Send("/hooks/gateway/alpha", body, Standard(_standardSecret, id, body));
        var otherBody = Body(NewMarker());
        var changed = await Send("/hooks/gateway/alpha", otherBody, Standard(_standardSecret, id, otherBody));

        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.Equal(HttpStatusCode.OK, again.Status);
        Assert.Equal(first.Text, again.Text);
        Assert.Equal(first.Text, changed.Text);
        Assert.Single(await PingsAsync(marker));
    }

    [Fact]
    public async Task A_wrong_signature_an_old_timestamp_no_signature_or_an_unknown_registration_is_401_and_changes_nothing()
    {
        var marker = NewMarker();
        var body = Body(marker);
        var other = "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));

        var answers = new[]
        {
            await Send("/hooks/gateway/alpha", body, Standard(other, Guid.NewGuid().ToString(), body)),
            await Send("/hooks/gateway/alpha", body, Standard(_standardSecret, Guid.NewGuid().ToString(), body, DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds())),
            await Send("/hooks/gateway/alpha", body, []),
            await Send("/hooks/gateway/alpha", body.Replace(marker, marker + "x", StringComparison.Ordinal), Standard(_standardSecret, Guid.NewGuid().ToString(), body)),
            await Send("/hooks/gateway/gamma", body, Standard(_standardSecret, Guid.NewGuid().ToString(), body)),
            await Send("/hooks/gateway/beta", body, Standard(_standardSecret, Guid.NewGuid().ToString(), body)),
        };

        Assert.All(answers, static a => Assert.Equal(HttpStatusCode.Unauthorized, a.Status));
        // An unknown registration answers exactly as a bad signature does (the code and the title; the trace id differs per request).
        Assert.Equal(Problem(answers[0].Text), Problem(answers[4].Text));
        Assert.Empty(await PingsAsync(marker));
        Assert.Empty(await PingsAsync(marker + "x"));
    }

    [Fact]
    public async Task A_failed_answer_commits_nothing_and_the_senders_retry_runs_again()
    {
        var marker = "reject-" + Guid.NewGuid().ToString("N");
        var body = Body(marker);
        var id = Guid.NewGuid().ToString();

        var first = await Send("/hooks/gateway/alpha", body, Standard(_standardSecret, id, body));
        var retry = await Send("/hooks/gateway/alpha", body, Standard(_standardSecret, id, body));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, first.Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, retry.Status);
        Assert.Empty(await PingsAsync(marker));
    }

    [Fact]
    public async Task An_answer_too_large_to_keep_still_keeps_the_event_id_so_a_repeat_has_no_second_effect()
    {
        var marker = "big-" + Guid.NewGuid().ToString("N");
        var body = Body(marker);
        var id = Guid.NewGuid().ToString();

        var first = await Send("/hooks/gateway/alpha", body, Standard(_standardSecret, id, body));
        var again = await Send("/hooks/gateway/alpha", body, Standard(_standardSecret, id, body));

        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.Equal(300 * 1024, first.Text.Length);
        Assert.Equal(HttpStatusCode.OK, again.Status);
        Assert.Single(await PingsAsync(marker));
    }

    [Fact]
    public async Task A_body_over_the_limit_is_413()
    {
        var body = Body(NewMarker() + new string('x', 5000));

        var response = await Send("/hooks/gateway/alpha", body, Standard(_standardSecret, Guid.NewGuid().ToString(), body));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.Status);
    }

    [Fact]
    public async Task A_handler_that_fails_releases_the_event_id_so_the_senders_retry_runs_again()
    {
        var body = Body("fail-" + Guid.NewGuid().ToString("N"));
        var id = Guid.NewGuid().ToString();

        var first = await Send("/hooks/gateway/alpha", body, Standard(_standardSecret, id, body));
        var retry = await Send("/hooks/gateway/alpha", body, Standard(_standardSecret, id, body));

        Assert.Equal(HttpStatusCode.InternalServerError, first.Status);
        Assert.Equal(HttpStatusCode.InternalServerError, retry.Status);
    }

    [Fact]
    public async Task A_senders_own_hmac_scheme_is_verified_and_its_event_id_comes_from_the_body()
    {
        await using (var scope = _host.Services.CreateAsyncScope())
        using (AmbientTenantContext.Use(TenantA))
        {
            await scope.ServiceProvider.GetRequiredService<ISettings>().SetAsync(Secret, SettingLevel.Tenant, _hmacSecret, new SettingContext(TenantA));
        }

        var marker = NewMarker();
        var body = Body(marker);
        var at = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(_hmacSecret), Encoding.UTF8.GetBytes(at + "." + body)));

        var good = await Send("/hooks/legacy", body, new() { ["X-Signature"] = "sha256=" + signature, ["X-Timestamp"] = at });
        var repeat = await Send("/hooks/legacy", body, new() { ["X-Signature"] = "sha256=" + signature, ["X-Timestamp"] = at });
        var bad = await Send("/hooks/legacy", body, new() { ["X-Signature"] = "sha256=" + new string('0', 64), ["X-Timestamp"] = at });

        Assert.Equal(HttpStatusCode.OK, good.Status);
        Assert.Equal(HttpStatusCode.OK, repeat.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, bad.Status);
        Assert.Single(await PingsAsync(marker));

        await using (var scope = _host.Services.CreateAsyncScope())
        using (AmbientTenantContext.Use(TenantA))
        {
            await scope.ServiceProvider.GetRequiredService<ISettings>().SetAsync(Secret, SettingLevel.Tenant, _standardSecret, new SettingContext(TenantA));
        }
    }

    [Fact]
    public void An_endpoint_under_the_api_or_without_its_settings_is_refused_when_it_is_mapped()
    {
        var builder = WebApplication.CreateBuilder();
        using var app = builder.Build();

        Assert.Throws<ArgumentException>(() => app.MapEolentIncomingWebhook("/api/v1/hooks", "x", static o =>
        {
            o.BoundTenant = static _ => TenantA;
            o.SecretSetting = Secret;
            o.ProcessingErrorCode = "Shop.Gateway.Processing";
        }, HandleAsync));
        Assert.Throws<ArgumentException>(() => app.MapEolentIncomingWebhook("/hooks/x", "x", static o => o.SecretSetting = Secret, HandleAsync));
    }

    private static Dictionary<string, string> Basic(string user, string password) => new() { ["Authorization"] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password)) };

    [Fact]
    public async Task A_Basic_credential_verifies_a_sender_that_cannot_sign_and_the_event_id_is_claimed_once()
    {
        var marker = NewMarker();
        var body = Body(marker);

        var first = await Send("/hooks/basic", body, Basic("sender", _standardSecret));
        var again = await Send("/hooks/basic", body, Basic("sender", _standardSecret));

        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.Equal(HttpStatusCode.OK, again.Status);
        var ping = Assert.Single(await PingsAsync(marker));
        Assert.Equal(TenantA, ping.TenantId);
    }

    [Fact]
    public async Task A_wrong_password_a_wrong_user_no_credential_or_an_unreadable_one_is_401_and_changes_nothing()
    {
        var marker = NewMarker();
        var body = Body(marker);

        var answers = new[]
        {
            await Send("/hooks/basic", body, Basic("sender", "wrong")),
            await Send("/hooks/basic", body, Basic("someone", _standardSecret)),
            await Send("/hooks/basic", body, []),
            await Send("/hooks/basic", body, new() { ["Authorization"] = "Basic not-base64!" }),
            await Send("/hooks/basic", body, new() { ["Authorization"] = "Bearer " + _standardSecret }),
            await Send("/hooks/basic", body, Standard(_standardSecret, Guid.NewGuid().ToString(), body)),
        };

        Assert.All(answers, static a => Assert.Equal(HttpStatusCode.Unauthorized, a.Status));
        Assert.Empty(await PingsAsync(marker));
    }

    [Fact]
    public async Task Inbound_mail_is_claimed_by_its_message_id_even_when_the_signed_delivery_id_is_new()
    {
        var subject = NewMarker();
        var body = "{\"type\":\"mail.received\",\"data\":{\"messageId\":\"<" + subject + "@mail.test>\",\"from\":{\"address\":\"s@x.test\"},\"to\":[{\"address\":\"r@y.test\"}],\"subject\":\"" + subject + "\",\"receivedAt\":\"2026-12-17T10:00:00Z\",\"attachments\":[]}}";

        var first = await Send("/hooks/mail", body, Standard(_standardSecret, Guid.NewGuid().ToString(), body));
        var again = await Send("/hooks/mail", body, Standard(_standardSecret, Guid.NewGuid().ToString(), body));

        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.Equal(HttpStatusCode.OK, again.Status);
        Assert.Single(await PingsAsync(subject));
    }
}

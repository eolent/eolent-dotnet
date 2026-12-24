using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Audit.Api;
using Eolent.Identity.Api;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Eolent.Tenants.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Identity.Tests;

/// <summary>The identity module in a real pipeline (authentication, permissions from the module's own roles, errors, ETags, idempotency, the data layer on the in-memory provider).</summary>
public sealed class IdentityHost : IAsyncDisposable
{
    /// <summary>An administrator of tenant A (seeded).</summary>
    public static readonly Guid Admin = Guid.Parse("a0000000-0000-4000-8000-0000000000aa");

    /// <summary>A user of tenant A who may read users and roles only (seeded).</summary>
    public static readonly Guid Reader = Guid.Parse("a0000000-0000-4000-8000-0000000000bb");

    /// <summary>A user of tenant A with no permission at all (seeded).</summary>
    public static readonly Guid Nobody = Guid.Parse("a0000000-0000-4000-8000-0000000000cc");

    /// <summary>An administrator of tenant B (seeded).</summary>
    public static readonly Guid OtherAdmin = Guid.Parse("b0000000-0000-4000-8000-0000000000aa");

    private readonly WebApplication _app;
    private readonly Type _context;
    private readonly TestTokenIssuer _issuer = new();

    private sealed class Context(DbContextOptions<Context> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models);

    // A single deployment has no tenants module, so its model has no Tenant: EF builds the model once per context type and keeps it for the process, so the two kinds of host need two types, or
    // whichever host is built first decides the model of the other ("Cannot create a DbSet for 'Tenant'").
    private sealed class SingleContext(DbContextOptions<SingleContext> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models);

    private sealed class Directory : ITenantDirectory
    {
        private static readonly TenantInfo[] All = [new(ConformanceFixture.TenantA, "alpha", TenantStatus.Active), new(ConformanceFixture.TenantB, "beta", TenantStatus.Active)];

        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(All.FirstOrDefault(t => t.Id == id));

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult(All.FirstOrDefault(t => t.Slug == slug));
    }

    /// <summary>
    /// Starts the host. With <paramref name="singleTenant"/> it is a single deployment (hub ADR 0017) whose built-in tenant is tenant A: no tenants module (an optional dependency of identity, hub ADR 0023), no
    /// tenant B, and its seed has tenant A's principals only.
    /// </summary>
    /// <param name="configure">Changes to the settings.</param>
    /// <param name="environment">The environment of the host.</param>
    /// <param name="services">Changes to the services.</param>
    /// <param name="singleTenant">A single deployment.</param>
    /// <param name="store">A database that outlives the host (the move from single to multi, plan S5): the in-memory database of this name in this root, or a new one when null.</param>
    /// <param name="modulesConfigure">More modules, or the manifest options (the list of permissions held by everyone), next to the host's own.</param>
    public IdentityHost(Action<IDictionary<string, string?>>? configure = null, string environment = "Development", Action<IServiceCollection>? services = null, bool singleTenant = false, (InMemoryDatabaseRoot Root, string Name)? store = null, Action<EolentBuilder>? modulesConfigure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new Capture(Errors));
        var settings = new Dictionary<string, string?>
        {
            ["Identity:Issuers:0:Issuer"] = TestTokenIssuer.Issuer,
            ["Identity:Seed:Enabled"] = "true",
            ["Identity:Seed:Principals:0:TenantId"] = ConformanceFixture.TenantA.ToString(),
            ["Identity:Seed:Principals:0:PrincipalId"] = Admin.ToString(),
            ["Identity:Seed:Principals:0:Email"] = "admin@alpha.example",
            ["Identity:Seed:Principals:0:Administrator"] = "true",
            ["Identity:Seed:Principals:1:TenantId"] = ConformanceFixture.TenantA.ToString(),
            ["Identity:Seed:Principals:1:PrincipalId"] = Reader.ToString(),
            ["Identity:Seed:Principals:1:Email"] = "reader@alpha.example",
            ["Identity:Seed:Principals:1:Permissions:0"] = "Identity.Users.Read",
            ["Identity:Seed:Principals:1:Permissions:1"] = "Identity.Roles.Read",
            ["Identity:Seed:Principals:2:TenantId"] = ConformanceFixture.TenantA.ToString(),
            ["Identity:Seed:Principals:2:PrincipalId"] = Nobody.ToString(),
            ["Identity:Seed:Principals:2:Email"] = "nobody@alpha.example",
            ["Identity:Seed:Principals:3:TenantId"] = ConformanceFixture.TenantB.ToString(),
            ["Identity:Seed:Principals:3:PrincipalId"] = OtherAdmin.ToString(),
            ["Identity:Seed:Principals:3:Email"] = "admin@beta.example",
            ["Identity:Seed:Principals:3:Administrator"] = "true",
        };
        if (singleTenant)
        {
            foreach (var key in settings.Keys.Where(static k => k.StartsWith("Identity:Seed:Principals:3:", StringComparison.Ordinal)).ToList())
            {
                settings.Remove(key);
            }
        }

        configure?.Invoke(settings);
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddEolent(modules =>
        {
            if (!singleTenant)
            {
                modules.AddModule(new TenantsModule());
            }

            modules.AddModule(new AuditModule()).AddModule(new IdentityModule());
            modulesConfigure?.Invoke(modules);
        });
        if (singleTenant)
        {
            builder.Services.AddEolentTenancy(o =>
            {
                o.Mode = TenancyMode.SingleTenant;
                o.BuiltInTenantId = ConformanceFixture.TenantA;
            });
        }
        else
        {
            builder.Services.AddEolentTenancy();
            builder.Services.AddSingleton<ITenantDirectory, Directory>();
        }

        // A cache that lasts a millisecond: a change of grants is seen by the next request.
        builder.Services.AddEolentAuthorization(options => options.CacheDuration = TimeSpan.FromMilliseconds(1));
        builder.Services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
        builder.Services.AddSingleton<ISettingStore, InMemorySettingStore>();
        builder.Services.AddEolentSettings();
        builder.Services.AddEolentListQueries();
        var (root, database) = store ?? (new InMemoryDatabaseRoot(), Guid.NewGuid().ToString());
        _context = singleTenant ? typeof(SingleContext) : typeof(Context);
        if (singleTenant)
        {
            builder.Services.AddEolentData<SingleContext>((_, options) => options.UseInMemoryDatabase(database, root));
        }
        else
        {
            builder.Services.AddEolentData<Context>((_, options) => options.UseInMemoryDatabase(database, root));
        }

        builder.Services.AddEolentOutbox();
        builder.Services.AddEolentAudit();
        builder.Services.AddEolentTestAuthentication(_issuer);
        services?.Invoke(builder.Services);
        _app = builder.Build();
        _app.UseEolentProblemDetails();
        _app.UseRouting();
        _app.UseAuthentication();
        _app.UseEolentAuthenticationCheck();
        _app.UseEolentTenancy();
        _app.UseEolentAuthorization();
        if (!singleTenant)
        {
            _app.MapEolentTenants();
        }

        _app.MapEolentAudit();
        _app.MapEolentIdentity();
        _app.StartAsync().GetAwaiter().GetResult();
    }

    public List<string> Errors { get; } = [];

    /// <summary>The types of the messages the outbox holds (delivered or not), one per message.</summary>
    public async Task<IReadOnlyList<string>> OutboxTypesAsync()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var context = (EolentDbContext)scope.ServiceProvider.GetRequiredService(_context);
        return await context.Outbox.AsNoTracking().Select(static r => r.Type).ToListAsync();
    }

    public IServiceProvider Services => _app.Services;

    /// <summary>
    /// Waits until the outbox holds a message of <paramref name="type"/> and has delivered every message (at most 10 seconds), and fails when one is dead: what the subscribers of that event did is
    /// then done. Naming the event keeps an empty outbox from passing.
    /// </summary>
    public async Task WaitForOutboxAsync(string type)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            await using var scope = _app.Services.CreateAsyncScope();
            var context = (EolentDbContext)scope.ServiceProvider.GetRequiredService(_context);
            var rows = await context.Outbox.AsNoTracking().ToListAsync();
            Assert.DoesNotContain(rows, static r => r.Dead);
            if (rows.Exists(r => r.Type == type) && rows.TrueForAll(static r => r.DeliveredAt is not null))
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"The outbox did not hold and deliver a {type} message within 10 seconds.");
    }

    private sealed class Capture(List<string> errors) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Sink(errors);

        public void Dispose()
        {
        }

        private sealed class Sink(List<string> errors) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => errors.Add(exception?.ToString() ?? formatter(state, exception));
        }
    }

    /// <summary>A client with a token that carries exactly these claims (what the token of an external identity provider looks like).</summary>
    public HttpClient ClientWith(IReadOnlyDictionary<string, object> claims, TimeSpan? lifetime = null)
    {
        var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _issuer.IssueClaims(claims, lifetime));
        return client;
    }

    public HttpClient Client(Guid subject, Guid? tenant = null) => ClientFor(new TestPrincipal("test", subject, tenant ?? (subject == OtherAdmin ? ConformanceFixture.TenantB : ConformanceFixture.TenantA)));

    /// <summary>A client whose token has no tenant claim: a host operator's in a multi deployment, a user's of the built-in tenant in a single one.</summary>
    public HttpClient ClientWithoutTenant(Guid subject) => ClientFor(new TestPrincipal("test", subject));

    private HttpClient ClientFor(TestPrincipal principal)
    {
        var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _issuer.Issue(principal));
        return client;
    }

    public static StringContent Json(object body, string contentType = "application/json") => new(JsonSerializer.Serialize(body), Encoding.UTF8, contentType);

    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _issuer.Dispose();
    }
}

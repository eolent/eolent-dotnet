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
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Eolent.Invoicing.Api;
using Eolent.Parties.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Invoicing.Tests;

/// <summary>
/// The Parties module in a real pipeline (tenancy, authentication, permissions, errors, ETags, idempotency, the data layer on the in-memory provider): what the endpoints do over HTTP. The in-memory provider
/// enforces no unique index, so the rules the database enforces are tested on PostgreSQL and SQL Server in the data contract.
/// </summary>
public sealed class InvoicingHost : IAsyncDisposable
{
    public static readonly Guid Admin = Guid.Parse("a0000000-0000-4000-8000-0000000000aa");

    public static readonly Guid Reader = Guid.Parse("a0000000-0000-4000-8000-0000000000bb");

    public static readonly Guid Operator = Guid.Parse("c0000000-0000-4000-8000-0000000000cc");

    private readonly WebApplication _app;
    private readonly TestTokenIssuer _issuer = new();

    private sealed class Context(DbContextOptions<Context> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models);

    private sealed class Tenants : ITenantDirectory
    {
        private readonly Dictionary<Guid, TenantInfo> _all = new()
        {
            [ConformanceFixture.TenantA] = new(ConformanceFixture.TenantA, "alpha", TenantStatus.Active),
            [ConformanceFixture.TenantB] = new(ConformanceFixture.TenantB, "beta", TenantStatus.Active),
        };

        public void Suspend(Guid id)
        {
            lock (_all)
            {
                _all[id] = _all[id] with { Status = TenantStatus.Suspended };
            }
        }

        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken)
        {
            lock (_all)
            {
                return Task.FromResult(_all.TryGetValue(id, out var tenant) ? tenant : null);
            }
        }

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken)
        {
            lock (_all)
            {
                return Task.FromResult(_all.Values.FirstOrDefault(t => t.Slug == slug));
            }
        }
    }

    private readonly Tenants _tenants = new();

    /// <summary>Suspends a tenant: every request in it, and every print link of it, is refused from now on.</summary>
    public void Suspend(Guid tenantId) => _tenants.Suspend(tenantId);

    public InvoicingHost()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new Capture(Errors));
        // The host keeps the request path out of its logs (a print link is in it, PRD I12d): the framework's request logging (Microsoft.AspNetCore.Hosting.Diagnostics, the category the sample host silences) is at Warning, and everything the application logs is captured here.
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Logging.AddProvider(new CaptureAll(Logs));
        builder.Configuration["Parties:TombstoneSecret"] = "test-secret-of-the-installation";
        builder.Services.AddEolent(modules => modules.AddModule(new PartiesModule()).AddModule(new InvoicingModule()));
        builder.Services.AddEolentTenancy();
        builder.Services.AddSingleton<ITenantDirectory>(_tenants);
        builder.Services.AddEolentAuthorization(options => options.HostPrincipalsMayHoldTenantPermissions = true);
        var grants = new InMemoryGrantStore();
        grants.Set(Admin, ConformanceFixture.TenantA, true);
        grants.Set(Reader, ConformanceFixture.TenantA, false, "Invoicing.Invoices", "Invoicing.Invoices.Read", "Invoicing.Catalog", "Invoicing.Catalog.Read");
        grants.Set(ConformanceFixture.UserB.Subject, ConformanceFixture.TenantB, true);
        builder.Services.AddSingleton<IGrantStore>(grants);
        builder.Services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
        builder.Services.AddSingleton<ISettingStore, InMemorySettingStore>();
        builder.Services.AddEolentSettings();
        builder.Services.AddEolentListQueries();
        var database = Guid.NewGuid().ToString();
        builder.Services.AddEolentData<Context>((_, options) => options.UseInMemoryDatabase(database));
        builder.Services.AddEolentOutbox();
        // A store that fails on request, to see what a failure while opening a print link logs.
        builder.Services.AddScoped<Eolent.Invoicing.Application.IPrintLinkStore>(provider => new BreakablePrintLinks(new Eolent.Invoicing.Infrastructure.EfPrintLinkStore(provider.GetRequiredService<Context>()), this));
        builder.Services.AddEolentTestAuthentication(_issuer);
        _app = builder.Build();
        _app.UseEolentProblemDetails();
        _app.UseRouting();
        _app.UseAuthentication();
        _app.UseEolentAuthenticationCheck();
        _app.UseEolentTenancy();
        _app.UseEolentAuthorization();
        _app.MapEolentParties();
        _app.MapEolentInvoicing();
        _app.StartAsync().GetAwaiter().GetResult();
    }

    public List<string> Errors { get; } = [];

    /// <summary>When true the print link store fails on every read, like a dropped database connection.</summary>
    public bool BreakPrintLinkReads { get; set; }

    private sealed class BreakablePrintLinks(Eolent.Invoicing.Application.IPrintLinkStore inner, InvoicingHost host) : Eolent.Invoicing.Application.IPrintLinkStore
    {
        public void Add(Eolent.Invoicing.Domain.PrintLink link) => inner.Add(link);

        public Task<Eolent.Invoicing.Domain.PrintLink?> FindByHashAsync(byte[] tokenHash, CancellationToken cancellationToken)
            => host.BreakPrintLinkReads ? throw new TimeoutException("the database did not answer") : inner.FindByHashAsync(tokenHash, cancellationToken);

        public Task<bool> TryConsumeAsync(Guid id, DateTimeOffset now, CancellationToken cancellationToken) => inner.TryConsumeAsync(id, now, cancellationToken);

        public Task PurgeAsync(DateTimeOffset before, CancellationToken cancellationToken) => inner.PurgeAsync(before, cancellationToken);
    }

    /// <summary>Every line the application and the framework (from Warning on) logged, as text.</summary>
    public List<string> Logs { get; } = [];

    private sealed class CaptureAll(List<string> lines) : Microsoft.Extensions.Logging.ILoggerProvider
    {
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Sink(lines, categoryName);

        public void Dispose()
        {
        }

        private sealed class Sink(List<string> lines, string category) : Microsoft.Extensions.Logging.ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (lines)
                {
                    lines.Add($"{category}: {formatter(state, exception)} {exception}");
                }
            }
        }
    }

    public IServiceProvider Services => _app.Services;

    private sealed class Capture(List<string> errors) : Microsoft.Extensions.Logging.ILoggerProvider
    {
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Sink(errors);

        public void Dispose()
        {
        }

        private sealed class Sink(List<string> errors) : Microsoft.Extensions.Logging.ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => logLevel >= Microsoft.Extensions.Logging.LogLevel.Error;

            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => errors.Add(exception?.ToString() ?? formatter(state, exception));
        }
    }

    /// <summary>A client with no credential at all, like a browser tab that opens a print link.</summary>
    public HttpClient Anonymous() => _app.GetTestClient();

    /// <summary>Makes every print link expired, as if a minute had passed.</summary>
    public async Task ExpireAllPrintLinksAsync()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<Context>();
        foreach (var link in await context.Set<Eolent.Invoicing.Domain.PrintLink>().ToListAsync())
        {
            link.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        }

        await context.SaveChangesAsync();
    }

    /// <summary>The outbox rows and the print link rows as text, to look for what must not be there.</summary>
    public async Task<string> OutboxAndRowsAsText()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<Context>();
        var outbox = string.Join("\n", (await context.Outbox.AsNoTracking().ToListAsync()).Select(static r => r.Json));
        var links = string.Join("\n", (await context.Set<Eolent.Invoicing.Domain.PrintLink>().AsNoTracking().ToListAsync()).Select(static l => Convert.ToBase64String(l.TokenHash)));
        return outbox + "\n" + links;
    }

    public HttpClient Client(Guid subject, Guid? tenant = null)
    {
        var client = _app.GetTestClient();
        var principal = new TestPrincipal("test", subject, tenant ?? (subject == Operator ? null : ConformanceFixture.TenantA));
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

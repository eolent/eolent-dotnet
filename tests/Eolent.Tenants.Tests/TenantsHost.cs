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
using Eolent.Tenants.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Tenants.Tests;

/// <summary>The tenants module in a real pipeline (authentication, permissions, errors, ETags, idempotency, the data layer on the in-memory provider): what the operations do over HTTP.</summary>
public sealed class TenantsHost : IAsyncDisposable
{
    public static readonly Guid Operator = Guid.Parse("c0000000-0000-4000-8000-0000000000cc");

    public static readonly Guid ReadOnlyOperator = Guid.Parse("c0000000-0000-4000-8000-0000000000dd");

    public static readonly Guid NoRights = Guid.Parse("c0000000-0000-4000-8000-0000000000ee");

    public static readonly Guid TenantUser = Guid.Parse("a0000000-0000-4000-8000-0000000000aa");

    private readonly WebApplication _app;
    private readonly TestTokenIssuer _issuer = new();

    private sealed class Context(DbContextOptions<Context> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models);

    private sealed class Directory : ITenantDirectory
    {
        private static readonly TenantInfo[] All = [new(ConformanceFixture.TenantA, "alpha", TenantStatus.Active)];

        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(All.FirstOrDefault(t => t.Id == id));

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult(All.FirstOrDefault(t => t.Slug == slug));
    }

    public TenantsHost()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new Capture(Errors));
        builder.Services.AddEolent(modules => modules.AddModule(new TenantsModule()));
        builder.Services.AddEolentTenancy(options => options.ReservedLabels.Add("api"));
        builder.Services.AddSingleton<ITenantDirectory, Directory>();
        builder.Services.AddEolentAuthorization();
        var grants = new InMemoryGrantStore();
        grants.Set(Operator, null, false, "Tenants.Tenants.Read", "Tenants.Tenants.Create", "Tenants.Tenants.Update", "Tenants.Tenants.Suspend");
        grants.Set(ReadOnlyOperator, null, false, "Tenants.Tenants.Read");
        grants.Set(TenantUser, ConformanceFixture.TenantA, true);
        builder.Services.AddSingleton<IGrantStore>(grants);
        builder.Services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
        builder.Services.AddSingleton<ISettingStore, InMemorySettingStore>();
        builder.Services.AddEolentSettings();
        builder.Services.AddEolentListQueries();
        var database = Guid.NewGuid().ToString();
        builder.Services.AddEolentData<Context>((_, options) => options.UseInMemoryDatabase(database));
        builder.Services.AddEolentOutbox();
        builder.Services.AddEolentTestAuthentication(_issuer);
        _app = builder.Build();
        _app.UseEolentProblemDetails();
        _app.UseRouting();
        _app.UseAuthentication();
        _app.UseEolentAuthenticationCheck();
        _app.UseEolentTenancy();
        _app.UseEolentAuthorization();
        _app.MapEolentTenants();
        _app.StartAsync().GetAwaiter().GetResult();
    }

    public List<string> Errors { get; } = [];

    public IServiceProvider Services => _app.Services;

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

    public HttpClient Client(Guid subject)
    {
        var client = _app.GetTestClient();
        var principal = new TestPrincipal("test", subject, subject == TenantUser ? ConformanceFixture.TenantA : null);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _issuer.Issue(principal));
        return client;
    }

    public HttpClient Anonymous() => _app.GetTestClient();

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

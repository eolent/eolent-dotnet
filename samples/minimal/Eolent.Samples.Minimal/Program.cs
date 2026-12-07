using System;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Audit.Api;
using Eolent.Identity.Api;
using Eolent.Identity.Application;
using Eolent.Jobs.Api;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Data.PostgreSql;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Testing;
using Eolent.Localization.Api;
using Eolent.Samples.Minimal;
using Eolent.Tenants.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

// The smallest complete Eolent host: tenancy, permissions, a tenant-scoped entity with create, read, list and update, audit with its read API, localization, background jobs, and the OpenAPI description.
// Authentication is the test token issuer of the conformance fixtures: THIS SAMPLE IS NOT FOR PRODUCTION. A real host validates the tokens of its identity provider.
// Development: the identity module's seed and its pass-through issuer are refused in Production.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, EnvironmentName = SampleEnvironment.Name });
builder.Configuration.AddInMemoryCollection(Development.IdentitySettings());
var issuer = new TestTokenIssuer();
var connection = builder.Configuration["EOLENT_SAMPLE_CONNECTION"] ?? "Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=eolent_sample";

builder.Services.AddEolent(modules =>
{
    modules.AddModule(new TenantsModule());
    modules.AddModule(new IdentityModule());
    modules.AddModule(new AuditModule());
    modules.AddModule(new LocalizationModule());
    modules.AddModule(new JobsModule());
    modules.AddModule(new WidgetsModule());
});
builder.Services.AddEolentTenancy();
// The kernel's default is OFF. The sample turns the option on only because the conformance fixtures have an operator who reads a tenant's data once it acts within it (its host-level role names tenant
// permissions). WARNING: such a permission passes in EVERY tenant that operator switches into; do not copy this line unless you mean to give operators that reach.
builder.Services.AddEolentAuthorization(options => options.HostPrincipalsMayHoldTenantPermissions = true);
builder.Services.AddEolentPermissionTenantSwitch();
// The grants of the tenants' principals are the roles of the identity module; the host principal of the fixtures is not registered there, so its grants come from memory.
builder.Services.AddScoped<IGrantStore>(provider => new Development.FixtureGrants(provider.GetRequiredService<IdentityGrantStore>(), Development.HostGrants()));
builder.Services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
builder.Services.AddSingleton<ISettingStore, InMemorySettingStore>();
builder.Services.AddEolentSettings();
builder.Services.AddEolentListQueries();
builder.Services.AddEolentData<SampleContext>((_, options) => options.UseEolentPostgreSql(connection));
builder.Services.AddEolentAudit();
builder.Services.AddEolentOutbox();
// The scheduler polls every second so that the conformance suite's retries (backoff PT1S) end quickly; the default is 15 seconds.
builder.Services.AddEolentJobs(options => options.PollInterval = TimeSpan.FromSeconds(1));
builder.Services.AddEolentTestAuthentication(issuer);

var app = builder.Build();

app.UseEolentProblemDetails();
app.UseRouting();
app.UseAuthentication();
app.UseEolentAuthenticationCheck();
app.UseEolentTenancy();
app.UseEolentAuthorization();
app.MapEolentTenants();
app.MapEolentIdentity();
app.MapEolentLocalization();
app.MapEolentAudit();
app.MapEolentJobs();
app.MapEolentWidgets();
app.MapEolentOpenApi(options => options.Title = "Eolent minimal sample");

// `dotnet run -- --manifests=check` fails when a module's manifest does not list exactly the operations its endpoints declare; `--manifests=update` rewrites the manifests from the code (decision MF1).
if (args.FirstOrDefault(static a => a.StartsWith("--manifests=", StringComparison.Ordinal)) is { } mode)
{
    return ManifestTool.Run(mode["--manifests=".Length..], app);
}

// The sample creates its tables from the model; a real application owns migrations (docs/data-layer.md).
await using (var scope = app.Services.CreateAsyncScope())
{
    var context = scope.ServiceProvider.GetRequiredService<SampleContext>();
    for (var attempt = 1; ; attempt++)
    {
        try
        {
            await context.Database.EnsureCreatedAsync();
            break;
        }
        catch (Exception exception) when (attempt < 30 && exception is not OperationCanceledException)
        {
            // The database may still be starting (a service container in CI).
            await Task.Delay(TimeSpan.FromSeconds(1));
        }
    }
}

await Development.EnsureTenantsAsync(app.Services);
Development.WriteTokens(issuer);

await app.RunAsync();
return 0;

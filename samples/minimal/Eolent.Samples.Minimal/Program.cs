using System;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Audit.Api;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Data.PostgreSql;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Eolent.Localization.Api;
using Eolent.Samples.Minimal;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

// The smallest complete Eolent host: tenancy, permissions, a tenant-scoped entity with create, read, list and update, audit with its read API, localization, and the OpenAPI description.
// Authentication is the test token issuer of the conformance fixtures: THIS SAMPLE IS NOT FOR PRODUCTION. A real host validates the tokens of its identity provider.
var builder = WebApplication.CreateBuilder(args);
var issuer = new TestTokenIssuer();
var connection = builder.Configuration["EOLENT_SAMPLE_CONNECTION"] ?? "Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=eolent_sample";

builder.Services.AddEolent(modules =>
{
    modules.AddModule(new TenantsStandInModule());
    modules.AddModule(new AuditModule());
    modules.AddModule(new LocalizationModule());
    modules.AddModule(new WidgetsModule());
});
builder.Services.AddEolentTenancy();
builder.Services.AddSingleton<ITenantDirectory, Development.FixtureTenants>();
// WARNING: this lets a host-level role name tenant permissions, which then pass in EVERY tenant that operator switches into. Turn it on only for operators you mean to give that reach; a copy of this sample should not do it by default.
// The conformance fixtures have an operator who can read a tenant's data once it acts within it: its host-level role names the tenant permissions, which this option lets it hold.
builder.Services.AddEolentAuthorization(options => options.HostPrincipalsMayHoldTenantPermissions = true);
builder.Services.AddEolentPermissionTenantSwitch();
builder.Services.AddSingleton<IGrantStore>(Development.Grants());
builder.Services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
builder.Services.AddSingleton<ISettingStore, InMemorySettingStore>();
builder.Services.AddEolentSettings();
builder.Services.AddEolentListQueries();
builder.Services.AddEolentData<SampleContext>((_, options) => options.UseEolentPostgreSql(connection));
builder.Services.AddEolentAudit();
builder.Services.AddEolentOutbox();
builder.Services.AddEolentTestAuthentication(issuer);

var app = builder.Build();

app.UseEolentProblemDetails();
app.UseRouting();
app.UseAuthentication();
app.UseEolentAuthenticationCheck();
app.UseEolentTenancy();
app.UseEolentAuthorization();
app.MapEolentAccess(WidgetEndpoints.Module);
app.MapEolentLocalization();
app.MapEolentAudit();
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

Development.WriteTokens(issuer);

await app.RunAsync();
return 0;

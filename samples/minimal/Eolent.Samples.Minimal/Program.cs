using System;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Audit.Api;
using Eolent.Files.Api;
using Eolent.Files.PublicImages;
using Eolent.Identity.Api;
using Eolent.Identity.Application;
using Eolent.Jobs.Api;
using Eolent.Kafka;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Data.PostgreSql;
using Eolent.Kernel.Http;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Testing;
using Eolent.Localization.Api;
using Eolent.Mail.Api;
using Eolent.Samples.Minimal;
using Eolent.Settings.Api;
using Eolent.Tenants.Api;
using Eolent.Webhooks.Api;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

// The smallest complete Eolent host: tenancy, permissions, a tenant-scoped entity with create, read, list and update, audit with its read API, localization, background jobs, and the OpenAPI description.
// Authentication is the test token issuer of the conformance fixtures: THIS SAMPLE IS NOT FOR PRODUCTION. A real host validates the tokens of its identity provider.
// Development: the identity module's seed and its pass-through issuer are refused in Production.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, EnvironmentName = SampleEnvironment.Name });
var permissionService = builder.Configuration["EOLENT_SAMPLE_PERMISSION_SERVICE"];
builder.Configuration.AddInMemoryCollection(Development.IdentitySettings(permissionService, builder.Configuration["EOLENT_SAMPLE_BENCH"] == "1"));
using var key = System.Security.Cryptography.RSA.Create(2048);
var issuer = new TestTokenIssuer(key);
var providerTokens = new ProviderTokens(key, issuer);
// The test bench of the frontend kit (the gadgets module and the host operator's tenants screens): never in the conformance run or the published description.
var bench = builder.Configuration["EOLENT_SAMPLE_BENCH"] == "1";
var connection = builder.Configuration["EOLENT_SAMPLE_CONNECTION"] ?? "Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=eolent_sample";

// The Kafka module (KafkaConformance), when a broker is named: the sample runs without one otherwise.
var kafka = builder.Configuration["EOLENT_SAMPLE_KAFKA"] is { Length: > 0 } brokers ? brokers : null;

builder.Services.AddEolent(modules =>
{
    modules.AddModule(new TenantsModule());
    modules.AddModule(new IdentityModule());
    modules.AddModule(new AuditModule());
    modules.AddModule(new LocalizationModule());
    modules.AddModule(new JobsModule());
    modules.AddModule(new SettingsModule());
    modules.AddModule(new WebhooksModule());
    modules.AddModule(new MailModule());
    // The encoder turns public pictures on (notes declare publicImages).
    modules.AddModule(new FilesModule(builder.Configuration) { PublicImageEncoder = new SkiaPublicImageEncoder() });
    modules.AddModule(new WidgetsModule());
    modules.AddModule(new RegistersModule());
    modules.AddModule(new NotesModule());
    modules.AddModule(new ContractsModule());
    modules.AddModule(new DealsModule());
    modules.AddModule(new SalesModule());
    if (kafka is not null)
    {
        modules.AddModule(new KafkaModule(KafkaConformance.Options(kafka)));
    }
    if (bench)
    {
        modules.AddModule(new GadgetsModule());
    }
});
builder.Services.AddEolentTenancy();
// The most lines of one order, quote or visit (500 without it); the conformance run sets a small one.
builder.Services.AddEolentLineLimit(builder.Configuration.GetValue("Eolent:Lines:MaxPerRecord", Eolent.Kernel.Lines.LineLimit.Default));
// The kernel's default is OFF. The sample turns the option on only because the conformance fixtures have an operator who reads a tenant's data once it acts within it (its host-level role names tenant
// permissions). WARNING: such a permission passes in EVERY tenant that operator switches into; do not copy this line unless you mean to give operators that reach.
builder.Services.AddEolentAuthorization(options =>
{
    options.HostPrincipalsMayHoldTenantPermissions = true;

    // The external grants run: a change at the source reaches the checks sooner, so the suite's 60 seconds keep a margin.
    if (!string.IsNullOrEmpty(permissionService))
    {
        options.CacheDuration = TimeSpan.FromSeconds(5);
    }

    // The conformance run in CI sets a short time: its groups category waits for a change of grants about nine times, each up to this long. Unset, the kernel's default (30 seconds) holds.
    if (builder.Configuration.GetValue<int?>("EOLENT_SAMPLE_GRANTS_CACHE_SECONDS") is { } grantsCacheSeconds)
    {
        options.CacheDuration = TimeSpan.FromSeconds(grantsCacheSeconds);
    }
});
builder.Services.AddEolentPermissionTenantSwitch();
// The grants of the tenants' principals are the roles of the identity module; the host principal of the fixtures is not registered there, so its grants come from memory.
// With Identity:ExternalGrants:CheckUri (the external grants run of the conformance suite) the tenants' grants come from the permission service through the module's ExternalGrantStore.
builder.Services.AddScoped<IGrantStore>(provider => new Development.FixtureGrants(
    provider.GetRequiredService<IdentityOptions>().ExternalGrants.Enabled ? provider.GetRequiredService<ExternalGrantStore>() : provider.GetRequiredService<IdentityGrantStore>(),
    Development.HostGrants(bench)));
builder.Services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
builder.Services.AddEolentSettings();
// The key ring of the secret settings (Widgets.Register.ApiKey): Eolent:DataProtection:KeysPath keeps it; the sample runs with the default (keys in the user profile).
builder.Services.AddEolentDataProtection(builder.Configuration);
// The incoming webhook of the conformance suite (IncomingHooks): the sender's registration "alpha" is tenant A's.
builder.Services.AddSingleton<IIncomingWebhookRegistrations, IncomingHooks.Registrations>();
builder.Services.AddScoped<Eolent.Kernel.Mail.IInboundMailHandler, InboundMailHooks.SubjectWidgetHandler>();
if (kafka is not null)
{
    builder.Services.AddScoped<Eolent.Kernel.Outbox.IEventSubscriber, KafkaConformance.MarkerWidgetHandler>();
}
// Webhook targets are checked (no internal addresses); Eolent:OutgoingAddresses:Exempt names the conformance suite's receiver in CI (a test deployment only).
builder.Services.AddEolentOutgoingAddresses(builder.Configuration);
builder.Services.AddEolentListQueries();
builder.Services.AddEolentData<SampleContext>((_, options) => options.UseEolentPostgreSql(connection));
builder.Services.AddEolentAudit();
builder.Services.AddEolentOutbox();
// The scheduler polls every second so that the conformance suite's retries (backoff PT1S) end quickly; the default is 15 seconds.
builder.Services.AddEolentJobs(options => options.PollInterval = TimeSpan.FromSeconds(1));
builder.Services.AddEolentTestAuthentication(issuer);
// The sample's test identity provider signs with the same key under its own issuer (ProviderTokens); EOLENT_GROUP_TOKENS_PORT starts the suite's group token endpoint on the loopback interface.
builder.Services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options => options.TokenValidationParameters.ValidIssuers = [TestTokenIssuer.Issuer, ProviderTokens.Issuer]);
if (int.TryParse(builder.Configuration["EOLENT_GROUP_TOKENS_PORT"], System.Globalization.CultureInfo.InvariantCulture, out var groupTokensPort))
{
    builder.Services.AddHostedService(_ => new GroupTokenEndpoint(providerTokens, groupTokensPort));
}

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
app.MapEolentSettings();
app.MapEolentWebhooks();
app.MapEolentWidgets();
app.MapEolentRegisters();
app.MapEolentNotes();
app.MapEolentContracts();
app.MapEolentDeals();
app.MapEolentSales();
SoftDeleteConformance.Map(app, app.Environment);
if (bench)
{
    app.MapEolentGadgets();
}

IncomingHooks.Map(app);
InboundMailHooks.Map(app);
MailConformance.Map(app, app.Environment);
QueueConformance.Map(app, app.Environment);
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
await IncomingHooks.SeedSecretAsync(app.Services, app.Configuration);
await InboundMailHooks.SeedSecretAsync(app.Services, app.Configuration);
await MailConformance.SeedAsync(app.Services, app.Configuration);
await Development.SeedFileLimitAsync(app.Services, app.Configuration);
await Development.SeedPublicImageSideAsync(app.Services, app.Configuration);
Development.WriteTokens(issuer, providerTokens);

await app.RunAsync();
return 0;

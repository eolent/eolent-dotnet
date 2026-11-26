using System;
using System.IO;
using System.Net.Http;
using Eolent.ReferenceIdp.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// The claim target of the reference identity provider. LOCAL USE ONLY: it refuses to start in the Production environment (the compose file sets Development, because ASP.NET's default is Production).
var builder = WebApplication.CreateBuilder(args);
if (builder.Environment.IsProduction())
{
    Console.Error.WriteLine("The claim target of the reference identity provider is for local use only and refuses to start in the Production environment.");
    return 1;
}

var keyFile = builder.Configuration["CLAIMS_SIGNING_KEY_FILE"] ?? "/claims/signing-key";
var tokenFile = builder.Configuration["CLAIMS_TOKEN_FILE"] ?? "/claims/token";
var bindingsFile = builder.Configuration["CLAIMS_BINDINGS_FILE"] ?? "/claims/bindings.json";
var api = builder.Configuration["ZITADEL_API"] ?? "http://zitadel-api:8080/";
var host = builder.Configuration["ZITADEL_HOST"] ?? "localhost:8080";

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(new TenantBindings(bindingsFile));
builder.Services.AddSingleton<IOrganisationTenants>(_ => new ZitadelOrganisationTenants(
    new HttpClient { BaseAddress = new Uri(api), Timeout = TimeSpan.FromSeconds(5) },
    () => ReadSecret(tokenFile) ?? throw new InvalidOperationException("The token file of the claim target does not exist yet."),
    host));
builder.Services.AddSingleton(sp => new ClaimTarget(() => ReadSecret(keyFile), sp.GetRequiredService<IOrganisationTenants>(), sp.GetRequiredService<TenantBindings>(), sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ClaimTarget>>()));

var app = builder.Build();

app.MapGet("/healthy", () => Results.Ok());
app.MapPost("/", async (HttpRequest request, ClaimTarget target) =>
{
    using var buffer = new MemoryStream();
    await request.Body.CopyToAsync(buffer, request.HttpContext.RequestAborted).ConfigureAwait(false);
    var answer = await target.HandleAsync(buffer.ToArray(), request.Headers["Zitadel-Signature"], request.HttpContext.RequestAborted).ConfigureAwait(false);
    return answer.Body is null ? Results.StatusCode((int)answer.Status) : Results.Json(answer.Body, statusCode: (int)answer.Status);
});

await app.RunAsync().ConfigureAwait(false);
return 0;

static string? ReadSecret(string path) => File.Exists(path) ? File.ReadAllText(path).Trim() : null;

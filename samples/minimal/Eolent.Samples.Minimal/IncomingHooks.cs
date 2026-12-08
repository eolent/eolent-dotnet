using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Eolent.Widgets.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Samples.Minimal;

/// <summary>
/// The incoming webhook of the conformance suite (spec/events.md section 10, category <c>incomingWebhooks</c>): <c>POST /hooks/conformance/alpha</c>, registered to tenant A, verifies Standard
/// Webhooks signatures with the tenant's secret setting <c>Widgets.Hooks.Secret</c>, and a verified <c>{"type": "conformance.ping", "data": {"marker": "..."}}</c> creates a widget named by the
/// marker in tenant A. The <c>tenantId</c> of the body is a decoy and is never read. Sample only: the secret comes from <c>EOLENT_INCOMING_WEBHOOK_SECRET</c> at start.
/// </summary>
internal static class IncomingHooks
{
    public const string SecretSetting = "Widgets.Hooks.Secret";

    /// <summary>The registrations of the sender: the segment <c>alpha</c> is tenant A's, nothing else is registered.</summary>
    internal sealed class Registrations : IIncomingWebhookRegistrations
    {
        public Task<Guid?> FindTenantAsync(string endpoint, string segment, CancellationToken cancellationToken)
            => Task.FromResult<Guid?>(endpoint == "conformance" && segment == "alpha" ? ConformanceFixture.TenantA : null);
    }

    public static void Map(IEndpointRouteBuilder endpoints)
        => endpoints.MapEolentIncomingWebhook("/hooks/conformance/{registration}", "conformance", static o =>
        {
            o.TenantRouteParameter = "registration";
            o.SecretSetting = SecretSetting;
            o.ProcessingErrorCode = "Widgets.Hooks.Processing";
        }, HandleAsync);

    /// <summary>Writes the secret of <c>EOLENT_INCOMING_WEBHOOK_SECRET</c> into tenant A's secret setting, when it is given.</summary>
    public static async Task SeedSecretAsync(IServiceProvider services, IConfiguration configuration)
    {
        if (configuration["EOLENT_INCOMING_WEBHOOK_SECRET"] is not { Length: > 0 } secret)
        {
            return;
        }

        using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISettings>().SetAsync(SecretSetting, SettingLevel.Tenant, secret, new SettingContext(ConformanceFixture.TenantA));
    }

    private static async Task<IResult> HandleAsync(IncomingWebhook hook, IServiceProvider services, CancellationToken cancellationToken)
    {
        using var json = hook.ReadJson();
        var marker = json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
            && json.RootElement.TryGetProperty("data", out var data) && data.ValueKind == System.Text.Json.JsonValueKind.Object
            && data.TryGetProperty("marker", out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
                ? value.GetString()
                : null;
        if (string.IsNullOrEmpty(marker) || marker.Length > 100)
        {
            return Results.Ok(new { ignored = hook.EventId });
        }

        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        services.GetRequiredService<SampleContext>().Widgets.Add(new Widget { Id = services.GetRequiredService<IIdGenerator>().NewId(), Name = marker, CreatedAt = now, UpdatedAt = now });
        await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken).ConfigureAwait(false);
        return Results.Ok(new { received = hook.EventId });
    }
}

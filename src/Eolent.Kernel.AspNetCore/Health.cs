using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Kernel.Health;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.AspNetCore;

/// <summary>The health endpoints of a host: <c>GET /health/live</c> and <c>GET /health/ready</c>.</summary>
public static class HealthEndpointExtensions
{
    /// <summary>How long the answer of <c>/health/ready</c> is kept (2 seconds): an anonymous endpoint must not open a database connection per request, and concurrent requests share one check.</summary>
    public static readonly TimeSpan DefaultReadinessCacheDuration = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Maps <c>GET /health/live</c> (the process answers: 200) and <c>GET /health/ready</c> (every registered <see cref="IReadinessCheck"/> is satisfied: 200, otherwise 503). They are infrastructure, outside <c>/api/v1</c>: no authentication, no tenant, no manifest entry and no OpenAPI path.
    /// The bodies are fixed JSON documents with a status and, when not ready, reason codes from the closed list of <see cref="ReadinessReasons"/>: nothing about the database, the migrations or the host leaves through them. Never cached.
    /// </summary>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="readinessCacheDuration">How long a readiness answer is reused; <see cref="DefaultReadinessCacheDuration"/> when null, zero to check on every request. Requests that arrive while a check runs wait for that check.</param>
    public static IEndpointRouteBuilder MapEolentHealth(this IEndpointRouteBuilder endpoints, TimeSpan? readinessCacheDuration = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var cacheDuration = readinessCacheDuration ?? DefaultReadinessCacheDuration;
        var gate = new object();
        Task<IReadOnlyList<string>>? current = null;
        var currentExpires = DateTimeOffset.MinValue;
        endpoints.MapGet("/health/live", static (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { status = "live" });
        }).WithMetadata(new EolentTenancyAttribute(Tenancy.None));

        endpoints.MapGet("/health/ready", async (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            Task<IReadOnlyList<string>> pending;
            lock (gate)
            {
                var now = DateTimeOffset.UtcNow;
                // One check at a time, and its answer is kept for a moment: the endpoint is anonymous.
                if (current is null || (current.IsCompleted && now >= currentExpires))
                {
                    var services = context.RequestServices;
                    current = RunChecksAsync(services.GetRequiredService<IServiceScopeFactory>());
                    currentExpires = now + cacheDuration;
                }

                pending = current;
            }

            var reasons = await pending.WaitAsync(context.RequestAborted).ConfigureAwait(false);
            if (reasons.Count == 0)
            {
                return Results.Json(new { status = "ready" });
            }

            return Results.Json(new { status = "not_ready", reasons }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }).WithMetadata(new EolentTenancyAttribute(Tenancy.None));
        return endpoints;
    }

    // The checks run in a scope of their own (not the request's: the answer is shared by several requests and outlives the first of them).
    private static async Task<IReadOnlyList<string>> RunChecksAsync(IServiceScopeFactory scopes)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Eolent.Kernel.Health");
            var reasons = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var check in scope.ServiceProvider.GetServices<IReadinessCheck>())
            {
                try
                {
                    var reason = await check.CheckAsync(default).ConfigureAwait(false);
                    if (reason is not null)
                    {
                        // Only the closed list leaves the host; a check that returns anything else is reported as plain "not ready".
                        reasons.Add(ReadinessReasons.All.Contains(reason) ? reason : ReadinessReasons.NotReady);
                    }
                }
#pragma warning disable CA1031 // A check that throws is a check that failed: the endpoint answers 503 and logs it.
                catch (Exception exception)
#pragma warning restore CA1031
                {
                    HealthLog.CheckFailed(logger, exception, check.GetType().Name);
                    reasons.Add(ReadinessReasons.NotReady);
                }
            }

            return [.. reasons];
        }
    }
}

internal static partial class HealthLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "A readiness check {Check} failed.")]
    internal static partial void CheckFailed(ILogger logger, Exception exception, string check);
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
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

    /// <summary>The longest a readiness check may run (5 seconds): a database that accepts a connection and then stalls must give the probe a 503, not a hang.</summary>
    public static readonly TimeSpan DefaultReadinessTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Maps <c>GET /health/live</c> (the process answers: 200) and <c>GET /health/ready</c> (every registered <see cref="IReadinessCheck"/> is satisfied: 200, otherwise 503). They are infrastructure, outside <c>/api/v1</c>: no authentication, no tenant, no manifest entry and no OpenAPI path.
    /// The bodies are fixed JSON documents with a status and, when not ready, reason codes from the closed list of <see cref="ReadinessReasons"/>: nothing about the database, the migrations or the host leaves through them. Never cached.
    /// </summary>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="readinessCacheDuration">How long a readiness answer is reused; <see cref="DefaultReadinessCacheDuration"/> when null, zero to check on every request. Requests that arrive while a check runs wait for that check.</param>
    /// <param name="readinessTimeout">The longest the checks may run together; <see cref="DefaultReadinessTimeout"/> when null. A check that has not answered by then is reported as not ready.</param>
    public static IEndpointRouteBuilder MapEolentHealth(this IEndpointRouteBuilder endpoints, TimeSpan? readinessCacheDuration = null, TimeSpan? readinessTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var cacheDuration = readinessCacheDuration ?? DefaultReadinessCacheDuration;
        var timeout = readinessTimeout ?? DefaultReadinessTimeout;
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
                    current = RunChecksAsync(services.GetRequiredService<IServiceScopeFactory>(), timeout);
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

    // The checks run in a scope of their own (not the request's: the answer is shared by several requests and outlives the first of them), within a time limit, and nothing that goes wrong in resolving or running them may leave this method: the answer is a reason code.
    private static async Task<IReadOnlyList<string>> RunChecksAsync(IServiceScopeFactory scopes, TimeSpan timeout)
    {
        var reasons = new SortedSet<string>(StringComparer.Ordinal);
        ILogger? logger = null;
        using var limit = new CancellationTokenSource(timeout);
        try
        {
            var scope = scopes.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Eolent.Kernel.Health");
                foreach (var check in scope.ServiceProvider.GetServices<IReadinessCheck>())
                {
                    // WaitAsync with the same token: the limit holds also for a check that ignores its cancellation token (the token is a request, not a guarantee).
                    var reason = await check.CheckAsync(limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
                    if (reason is not null)
                    {
                        // Only the closed list leaves the host; a check that returns anything else is reported as plain "not ready".
                        reasons.Add(ReadinessReasons.All.Contains(reason) ? reason : ReadinessReasons.NotReady);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            if (logger is not null)
            {
                HealthLog.TimedOut(logger, timeout.TotalSeconds);
            }

            reasons.Add(ReadinessReasons.NotReady);
        }
#pragma warning disable CA1031 // A check that cannot be built or that throws is a check that failed: the endpoint answers 503 and logs it.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            if (logger is not null)
            {
                HealthLog.CheckFailed(logger, exception);
            }

            reasons.Add(ReadinessReasons.NotReady);
        }

        return [.. reasons];
    }
}

internal static partial class HealthLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "A readiness check failed, or could not be built.")]
    internal static partial void CheckFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Not ready: the readiness checks did not answer within {Seconds} seconds.")]
    internal static partial void TimedOut(ILogger logger, double seconds);
}

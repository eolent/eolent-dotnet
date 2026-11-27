using System;
using System.Collections.Generic;
using System.Linq;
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
    /// <summary>
    /// Maps <c>GET /health/live</c> (the process answers: 200) and <c>GET /health/ready</c> (every registered <see cref="IReadinessCheck"/> is satisfied: 200, otherwise 503). They are infrastructure, outside <c>/api/v1</c>: no authentication, no tenant, no manifest entry and no OpenAPI path.
    /// The bodies are fixed JSON documents with a status and, when not ready, reason codes from the closed list of <see cref="ReadinessReasons"/>: nothing about the database, the migrations or the host leaves through them. Never cached.
    /// </summary>
    public static IEndpointRouteBuilder MapEolentHealth(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/health/live", static (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { status = "live" });
        }).WithMetadata(new EolentTenancyAttribute(Tenancy.None));

        endpoints.MapGet("/health/ready", static async (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Eolent.Kernel.Health");
            var reasons = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var check in context.RequestServices.GetServices<IReadinessCheck>())
            {
                try
                {
                    var reason = await check.CheckAsync(context.RequestAborted).ConfigureAwait(false);
                    if (reason is not null)
                    {
                        // Only the closed list leaves the host; a check that returns anything else is reported as plain "not ready".
                        reasons.Add(ReadinessReasons.All.Contains(reason) ? reason : ReadinessReasons.NotReady);
                    }
                }
                catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
                {
                    throw;
                }
#pragma warning disable CA1031 // A check that throws is a check that failed: the endpoint answers 503 and logs it.
                catch (Exception exception)
#pragma warning restore CA1031
                {
                    HealthLog.CheckFailed(logger, exception, check.GetType().Name);
                    reasons.Add(ReadinessReasons.NotReady);
                }
            }

            if (reasons.Count == 0)
            {
                return Results.Json(new { status = "ready" });
            }

            return Results.Json(new { status = "not_ready", reasons }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }).WithMetadata(new EolentTenancyAttribute(Tenancy.None));
        return endpoints;
    }
}

internal static partial class HealthLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "A readiness check {Check} failed.")]
    internal static partial void CheckFailed(ILogger logger, Exception exception, string check);
}

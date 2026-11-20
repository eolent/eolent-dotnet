using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Http;

namespace Eolent.Kernel.AspNetCore;

/// <summary>Writes the tenancy errors in the shape of spec/error-format.md. The general problem-details middleware (D8) takes this over; the shape stays.</summary>
internal static class ProblemWriter
{
    private static readonly Dictionary<string, string> Titles = new()
    {
        ["Eolent.Validation"] = "The request is not valid",
        ["Eolent.TenantRequired"] = "A tenant is required",
        ["Eolent.TenantNotFound"] = "The tenant does not exist",
        ["Eolent.TenantMismatch"] = "The request names different tenants",
        ["Eolent.TenantSuspended"] = "The tenant is suspended",
        ["Eolent.Forbidden"] = "Not permitted",
        ["Eolent.Unauthenticated"] = "Authentication is required",
    };

    public static async Task WriteAsync(HttpContext context, TenantError error)
    {
        context.Response.StatusCode = error.Status;
        context.Response.ContentType = "application/problem+json";
        if (error.Status == StatusCodes.Status401Unauthorized)
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
        }

        using var stream = new System.IO.MemoryStream();
        await using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "urn:eolent:error:" + error.Code);
            writer.WriteString("title", Titles.GetValueOrDefault(error.Code, error.Code));
            writer.WriteNumber("status", error.Status);
            writer.WriteString("code", error.Code);
            writer.WriteString("traceId", Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier);
            if (error.Parameter is not null)
            {
                writer.WriteStartArray("errors");
                writer.WriteStartObject();
                writer.WriteString("code", "Eolent.Validation.Invalid");
                writer.WriteString("parameter", error.Parameter);
                writer.WriteEndObject();
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        stream.Position = 0;
        await stream.CopyToAsync(context.Response.Body, context.RequestAborted).ConfigureAwait(false);
    }
}

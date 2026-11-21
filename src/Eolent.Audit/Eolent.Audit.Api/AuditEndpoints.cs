using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Eolent.Audit.Application;
using Eolent.Audit.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Audit.Api;

/// <summary>Maps the read operations of the audit log (spec/audit.md section 6). There is no operation that creates, changes or deletes an entry.</summary>
public static class AuditEndpoints
{
    /// <summary>The permission both operations need.</summary>
    public const string ReadPermission = "Audit.AuditLogs.Read";

    private const string CursorPurpose = "audit-logs";

    private static readonly ListQuerySpec Spec = new()
    {
        Filterable =
        [
            new("occurredAt", ListFilterType.Timestamp, Range: true),
            new("actor.id", ListFilterType.Uuid),
            new("actor.type"),
            new("onBehalfOf.id", ListFilterType.Uuid),
            new("kind"),
            new("outcome"),
            new("operation"),
            new("resource.type"),
            new("resource.id"),
            new("traceId"),
        ],
        Sortable = ["occurredAt"],
        DefaultSort = new ListSort("occurredAt", Descending: true),
    };

    /// <summary>
    /// Maps <c>GET /api/v1/audit-logs</c> (<c>auditAuditLogsList</c>) and <c>GET /api/v1/audit-logs/{id}</c> (<c>auditAuditLogsGet</c>): tenant-scoped, permission
    /// <c>Audit.AuditLogs.Read</c>, never cached. Call <c>AddEolentListQueries()</c> for the cursors.
    /// </summary>
    public static IEndpointRouteBuilder MapEolentAudit(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/api/v1/audit-logs", (Func<HttpContext, System.Threading.Tasks.Task<IResult>>)ListAsync)
            .RequirePermission(ReadPermission)
            .EolentOperation("audit", "auditAuditLogsList", Tenancy.TenantScoped, "AuditEntry", "The audit log of the current tenant, newest first.")
            .EolentList(Spec);
        endpoints.MapGet("/api/v1/audit-logs/{id}", (string id, HttpContext context) => GetAsync(id, context))
            .RequirePermission(ReadPermission)
            .EolentOperation("audit", "auditAuditLogsGet", Tenancy.TenantScoped, "AuditEntry", "One entry of the audit log of the current tenant.");
        return endpoints;
    }

    private static async System.Threading.Tasks.Task<IResult> GetAsync(string id, HttpContext context)
    {
        // An id that is not a UUID names nothing, like an id of another tenant: the same 404.
        var entry = Guid.TryParse(id, out var guid) ? await context.RequestServices.GetRequiredService<IAuditLogReader>().GetAsync(guid, context.RequestAborted).ConfigureAwait(false) : null;
        context.Response.Headers.CacheControl = "private, no-store";
        return entry is null ? throw EolentException.NotFound() : Results.Json(Item(entry));
    }

    private static async System.Threading.Tasks.Task<IResult> ListAsync(HttpContext context)
    {
        var request = ListQueryParser.Parse(context.Request, Spec);
        var codec = context.RequestServices.GetRequiredService<ListCursorCodec>();
        var descending = request.Sort[0].Descending;
        var query = new AuditListQuery(request.Limit, descending, Filter(request), After(codec, request), request.IncludeTotal);

        var page = await context.RequestServices.GetRequiredService<IAuditLogReader>().ListAsync(query, context.RequestAborted).ConfigureAwait(false);
        var response = new JsonObject { ["items"] = new JsonArray([.. page.Items.Select(static e => Item(e))]) };
        response["nextCursor"] = page.HasMore && page.Items.Count > 0
            ? codec.Encode(CursorPurpose, request, [page.Items[^1].OccurredAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), page.Items[^1].Id.ToString()])
            : null;
        if (page.Total is { } total)
        {
            response["totalCount"] = total;
        }

        context.Response.Headers.CacheControl = "private, no-store";
        return Results.Json(response);
    }

    private static AuditPosition? After(ListCursorCodec codec, ListRequest request)
    {
        if (request.Cursor is null)
        {
            return null;
        }

        var position = codec.Decode(CursorPurpose, request, request.Cursor);
        return position.Count == 2
            && DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
            && Guid.TryParse(position[1], out var id)
                ? new AuditPosition(at, id)
                : throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
    }

    private static AuditFilter Filter(ListRequest request)
    {
        DateTimeOffset? Bound(string op) => request.Ranges.FirstOrDefault(r => r.Property == "occurredAt" && r.Operator == op)?.Value is DateTimeOffset at ? at : null;
        IReadOnlyList<T> Values<T>(string property) => request.Equal.TryGetValue(property, out var values) ? [.. values.Cast<T>()] : [];
        return new AuditFilter
        {
            OccurredAtGte = Bound("gte"),
            OccurredAtGt = Bound("gt"),
            OccurredAtLte = Bound("lte"),
            OccurredAtLt = Bound("lt"),
            ActorIds = Values<Guid>("actor.id"),
            ActorTypes = Values<string>("actor.type"),
            OnBehalfOfIds = Values<Guid>("onBehalfOf.id"),
            Kinds = Values<string>("kind"),
            Outcomes = Values<string>("outcome"),
            Operations = Values<string>("operation"),
            ResourceTypes = Values<string>("resource.type"),
            ResourceIds = Values<string>("resource.id"),
            TraceIds = Values<string>("traceId"),
        };
    }

    // The entry as the event carried it: the stored JSON is the representation (spec/audit.md section 2).
    private static JsonNode Item(AuditEntry entry) => JsonNode.Parse(entry.Json)!;
}

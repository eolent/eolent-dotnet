using System;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.AspNetCore;

/// <summary>What the module of a soft-deletable entity says about its restore and purge operations (hub ADR 0039, spec/soft-delete.md sections 4 and 5).</summary>
/// <typeparam name="TResponse">The record as the API shows it: what a restore answers.</typeparam>
public sealed class SoftDeleteActions<TResponse>
{
    /// <summary>The manifest name of the module (<c>shop</c>).</summary>
    public required string Module { get; init; }

    /// <summary>The manifest entity (<c>Order</c>).</summary>
    public required string Entity { get; init; }

    /// <summary>The path of one record, with its id as the only parameter (<c>/api/v1/orders/{orderId}</c>).</summary>
    public required string RecordPath { get; init; }

    /// <summary>What the operation ids start with (<c>shopOrders</c>): <c>Restore</c> and <c>Purge</c> follow.</summary>
    public required string OperationPrefix { get; init; }

    /// <summary>The permission of restore (<c>Shop.Orders.Restore</c>).</summary>
    public required string RestorePermission { get; init; }

    /// <summary>The permission of purge (<c>Shop.Orders.Purge</c>).</summary>
    public required string PurgePermission { get; init; }

    /// <summary>Restores the deleted record with the id from the path and commits; returns the record, or throws <c>404</c> when it is not deleted or not visible to the caller (<c>SoftDeleteOperations&lt;TContext&gt;.RestoreAsync</c>).</summary>
    public required Func<HttpContext, string, Task<TResponse>> Restore { get; init; }

    /// <summary>Removes the deleted record with the id from the path for good and commits; throws <c>404</c> when it is not deleted or not visible (<c>SoftDeleteOperations&lt;TContext&gt;.PurgeAsync</c>).</summary>
    public required Func<HttpContext, string, Task> Purge { get; init; }
}

/// <summary>Maps the restore and purge operations of a soft-deletable entity, and helps its list answer <c>filter[deleted]=true</c>.</summary>
public static class SoftDeleteEndpoints
{
    /// <summary>The filter the list of a soft-deletable entity declares in its <see cref="ListQuerySpec"/> (<c>filter[deleted]</c>).</summary>
    public static ListFilterSpec DeletedFilter { get; } = new("deleted");

    /// <summary>Maps <c>POST .../actions/restore</c> (200 with the record) and <c>POST .../actions/purge</c> (204) under the path of the record.</summary>
    public static IEndpointRouteBuilder MapSoftDeleteActions<TResponse>(this IEndpointRouteBuilder endpoints, SoftDeleteActions<TResponse> actions)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(actions);
        var start = actions.RecordPath.IndexOf('{', StringComparison.Ordinal);
        var end = actions.RecordPath.IndexOf('}', StringComparison.Ordinal);
        if (start < 0 || end < start)
        {
            throw new ArgumentException("The record path must have its id as a route parameter.", nameof(actions));
        }

        var parameter = actions.RecordPath[(start + 1)..end];
        var restore = endpoints.MapPost(actions.RecordPath + "/actions/restore", (Func<HttpContext, Task<IResult>>)(async http =>
            Results.Ok(await actions.Restore(http, http.GetRouteValue(parameter) as string ?? string.Empty).ConfigureAwait(false))));
        restore.RequirePermission(actions.RestorePermission);
        restore.EolentOperation(actions.Module, actions.OperationPrefix + "Restore", Tenancy.TenantScoped, actions.Entity, "Bring a deleted record back, with its files and values. A record that is not deleted is 404.");
        restore.Produces<TResponse>(StatusCodes.Status200OK);
        var purge = endpoints.MapPost(actions.RecordPath + "/actions/purge", (Func<HttpContext, Task<IResult>>)(async http =>
        {
            await actions.Purge(http, http.GetRouteValue(parameter) as string ?? string.Empty).ConfigureAwait(false);
            return Results.NoContent();
        }));
        purge.RequirePermission(actions.PurgePermission);
        purge.EolentOperation(actions.Module, actions.OperationPrefix + "Purge", Tenancy.TenantScoped, actions.Entity, "Remove a deleted record for good, with its files and secrets. A record that is not deleted is 404; nothing can be restored afterwards.");
        purge.Produces(StatusCodes.Status204NoContent);
        return endpoints;
    }

    /// <summary>
    /// Whether a list request asks for the deleted records (<c>filter[deleted]=true</c>). Throws <c>403 Eolent.Forbidden</c> unless the caller holds <paramref name="restorePermission"/> or <paramref name="purgePermission"/>
    /// (spec/soft-delete.md section 4), and <c>400</c> for a value that is not <c>true</c> or <c>false</c>. <c>filter[deleted]=false</c> is the same as no filter. The list must declare <see cref="DeletedFilter"/>.
    /// </summary>
    public static async Task<bool> RequestsDeletedAsync(HttpContext http, ListRequest request, string restorePermission, string purgePermission)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Equal.TryGetValue(DeletedFilter.Name, out var values))
        {
            return false;
        }

        var texts = values.Select(static v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)).ToList();
        if (texts.Count != 1 || !bool.TryParse(texts[0], out var deleted))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("filter[deleted]")]);
        }

        if (!deleted)
        {
            return false;
        }

        var caller = http.RequestServices.GetRequiredService<ICallerAccessor>().Current ?? throw EolentException.Unauthenticated();
        var checker = http.RequestServices.GetRequiredService<IPermissionChecker>();
        if (!await checker.HasAsync(caller, restorePermission, http.RequestAborted).ConfigureAwait(false)
            && !await checker.HasAsync(caller, purgePermission, http.RequestAborted).ConfigureAwait(false))
        {
            throw EolentException.Forbidden();
        }

        return true;
    }
}

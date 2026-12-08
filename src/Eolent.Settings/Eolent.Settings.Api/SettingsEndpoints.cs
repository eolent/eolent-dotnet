using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Settings.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Settings.Api;

/// <summary>
/// A setting as the API shows it (spec/settings.md section 3): <c>value</c> and <c>isSet</c> for a setting that is not secret, <c>isSet</c> and, when it is set, <c>updatedAt</c> for a secret, never its value.
/// </summary>
public sealed record SettingResponse(
    string Name,
    string ValueType,
    string Scope,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Value,
    bool IsSet,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? UpdatedAt);

/// <summary>The settings (all of them on one page).</summary>
public sealed record SettingListResponse(IReadOnlyList<SettingResponse> Items, string? NextCursor);

/// <summary>The body of a set: the new value, of the setting's type.</summary>
public sealed record SetSettingRequest(JsonElement? Value);

/// <summary>
/// The operations of the settings module (spec/settings.md section 3), declared once with <c>EolentOperation</c>: the OpenAPI description and the manifest <c>operations</c> are generated from them (run
/// the module's tests with <c>EOLENT_UPDATE_MANIFESTS=1</c> to rewrite <c>module.json</c>). <c>/api/v1/settings</c> works on the current tenant's values; <c>/api/v1/host-settings</c> (tenancy
/// <c>none</c>, host permissions) on the deployment's, and is not offered in a single deployment.
/// </summary>
public static class SettingsEndpoints
{
    /// <summary>The module's manifest name.</summary>
    public const string Module = "settings";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Maps the operations of the module.</summary>
    public static IEndpointRouteBuilder MapEolentSettings(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        Map(endpoints, host: false);
        Map(endpoints, host: true);
        return endpoints;
    }

    private static void Map(IEndpointRouteBuilder endpoints, bool host)
    {
        var path = host ? "/api/v1/host-settings" : "/api/v1/settings";
        var prefix = host ? "settingsHostSettings" : "settingsSettings";
        var tenancy = host ? Tenancy.None : Tenancy.TenantScoped;
        var read = host ? "Settings.HostSettings.Read" : "Settings.Settings.Read";
        var manage = host ? "Settings.HostSettings.Manage" : "Settings.Settings.Manage";
        var entity = host ? "HostSettingValue" : "SettingValue";
        var whose = host ? "the deployment" : "the current tenant";

        endpoints.MapGet(path, async (HttpContext context, SettingsAdministration settings) => Show(await settings.ListAsync(host, context.RequestAborted).ConfigureAwait(false), context))
            .RequirePermission(read)
            .EolentOperation(Module, prefix + "List", tenancy, entity, host
                ? "Every declared setting with the deployment's value; a secret shows only whether it is set and when."
                : "The settings that can be set per tenant (scope tenant or user) with the values of the current tenant; a secret shows only whether it is set and when.")
            .Produces<SettingListResponse>(StatusCodes.Status200OK);
        endpoints.MapGet(path + "/{settingName}", async (string settingName, HttpContext context, SettingsAdministration settings) => Show(await settings.GetAsync(settingName, host, context.RequestAborted).ConfigureAwait(false), context))
            .RequirePermission(read)
            .EolentOperation(Module, prefix + "Get", tenancy, entity, $"One setting with the value of {whose}; a secret shows only whether it is set and when.")
            .Produces<SettingResponse>(StatusCodes.Status200OK);
        endpoints.MapPut(path + "/{settingName}", (Func<string, HttpContext, SettingsAdministration, Task<IResult>>)((settingName, context, settings) => SetAsync(settingName, context, settings, host)))
            .RequirePermission(manage)
            .EolentOperation(Module, prefix + "Set", tenancy, entity, $"Set the value of {whose}. The value has the setting's type; a secret cannot be empty and is never returned.")
            .Accepts<SetSettingRequest>("application/json")
            .Produces<SettingResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete(path + "/{settingName}", async (string settingName, HttpContext context, SettingsAdministration settings) =>
            {
                await settings.ClearAsync(settingName, host, context.RequestAborted).ConfigureAwait(false);
                return Results.NoContent();
            })
            .RequirePermission(manage)
            .EolentOperation(Module, prefix + "Clear", tenancy, entity, $"Clear the value of {whose}, so the next level applies; clearing a value that is not set is not an error.")
            .Produces(StatusCodes.Status204NoContent);
    }

    private static async Task<IResult> SetAsync(string settingName, HttpContext context, SettingsAdministration settings, bool host)
    {
        // An empty body, or one without a JSON content type, has no value (400 for /value); a body that is not JSON is malformed (400). Neither reaches the store.
        SetSettingRequest? body = null;
        if (context.Request.ContentLength is not 0)
        {
            try
            {
                body = await JsonSerializer.DeserializeAsync<SetSettingRequest>(context.Request.Body, JsonOptions, context.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
            }
        }

        var view = await settings.SetAsync(settingName, host, body?.Value, context.RequestAborted).ConfigureAwait(false);
        return Show(view, context);
    }

    private static IResult Show(SettingView view, HttpContext context)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        return Results.Json(Response(view));
    }

    private static IResult Show(IReadOnlyList<SettingView> views, HttpContext context)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        return Results.Json(new SettingListResponse([.. views.Select(Response)], null));
    }

    private static SettingResponse Response(SettingView view) => new(view.Name, view.ValueType, view.Scope, view.Value, view.IsSet, view.UpdatedAt);
}

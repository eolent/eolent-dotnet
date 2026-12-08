using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Webhooks.Domain;
using Eolent.Webhooks.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Webhooks.Api;

/// <summary>A subscription as the API shows it: never its secret.</summary>
public sealed record WebhookSubscriptionResponse(Guid Id, string Url, IReadOnlyList<string> EventTypes, bool Active, DateTimeOffset SecretSetAt, DateTimeOffset CreatedAt, string Version);

/// <summary>A subscription with the secret that was just generated: the answer of create and rotate, the only time the secret is shown.</summary>
public sealed record WebhookSubscriptionWithSecretResponse(Guid Id, string Url, IReadOnlyList<string> EventTypes, bool Active, DateTimeOffset SecretSetAt, DateTimeOffset CreatedAt, string Version, string Secret);

/// <summary>The subscriptions (all of them on one page).</summary>
public sealed record WebhookSubscriptionListResponse(IReadOnlyList<WebhookSubscriptionResponse> Items, string? NextCursor);

/// <summary>The body of a create.</summary>
public sealed record CreateWebhookSubscription(string Url, IReadOnlyList<string> EventTypes);

/// <summary>The body of a change (JSON Merge Patch): any of the three.</summary>
public sealed record UpdateWebhookSubscription(string? Url, IReadOnlyList<string>? EventTypes, bool? Active);

/// <summary>A delivery as the API shows it.</summary>
public sealed record WebhookDeliveryResponse(
    Guid Id,
    Guid SubscriptionId,
    Guid EventId,
    string EventType,
    string Status,
    int Attempts,
    DateTimeOffset CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LastAttemptAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? NextAttemptAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? LastStatus,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LastError);

/// <summary>A page of deliveries.</summary>
public sealed record WebhookDeliveryListResponse(IReadOnlyList<WebhookDeliveryResponse> Items, string? NextCursor);

/// <summary>
/// The operations of the webhooks module (spec/events.md section 9), declared once with <c>EolentOperation</c>: the OpenAPI description and the manifest <c>operations</c> are generated from them.
/// The tenant operations manage the current tenant's subscriptions and deliveries; the host ones (tenancy <c>none</c>, host permissions) the host's. A path that is not mapped, an unknown action
/// included, is <c>404</c>.
/// </summary>
public static class WebhooksEndpoints
{
    /// <summary>The module's manifest name.</summary>
    public const string Module = "webhooks";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly ListQuerySpec DeliverySpec = new()
    {
        Filterable = [new("subscriptionId", ListFilterType.Uuid), new("status")],
        Sortable = ["createdAt"],
        DefaultSort = new ListSort("createdAt", Descending: true),
    };

    /// <summary>Maps the operations. Call <c>AddEolentListQueries()</c> for the cursors of the delivery lists.</summary>
    public static IEndpointRouteBuilder MapEolentWebhooks(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        Map(endpoints, host: false);
        Map(endpoints, host: true);
        return endpoints;
    }

    private static void Map(IEndpointRouteBuilder endpoints, bool host)
    {
        var subscriptions = host ? "/api/v1/host-webhook-subscriptions" : "/api/v1/webhook-subscriptions";
        var deliveries = host ? "/api/v1/host-webhook-deliveries" : "/api/v1/webhook-deliveries";
        var subscriptionId = host ? "{hostWebhookSubscriptionId}" : "{webhookSubscriptionId}";
        var deliveryId = host ? "{hostWebhookDeliveryId}" : "{webhookDeliveryId}";
        var prefix = host ? "webhooksHost" : "webhooks";
        var tenancy = host ? Tenancy.None : Tenancy.TenantScoped;
        var permission = host ? "Webhooks.HostSubscriptions.Manage" : "Webhooks.Subscriptions.Manage";
        var subscriptionEntity = host ? "HostWebhookSubscription" : "WebhookSubscription";
        var deliveryEntity = host ? "HostWebhookDelivery" : "WebhookDelivery";
        var whose = host ? "the host (events without a tenant)" : "the current tenant";
        var idName = subscriptionId.Trim('{', '}');

        endpoints.MapGet(subscriptions, async (HttpContext context, WebhookAdministration admin) =>
            {
                var items = await admin.ListAsync(host, context.RequestAborted).ConfigureAwait(false);
                NoStore(context);
                return Results.Json(new WebhookSubscriptionListResponse([.. items.Select(Show)], null));
            })
            .RequirePermission(permission)
            .EolentOperation(Module, prefix + "SubscriptionsList", tenancy, subscriptionEntity, $"The webhook subscriptions of {whose}; a secret is never shown, only when it was set.")
            .Produces<WebhookSubscriptionListResponse>(StatusCodes.Status200OK);

        endpoints.MapPost(subscriptions, async (HttpContext context, WebhookAdministration admin) =>
            {
                var body = await ReadAsync<CreateWebhookSubscription>(context).ConfigureAwait(false);
                var created = await admin.CreateAsync(host, body?.Url, body?.EventTypes, context.RequestAborted).ConfigureAwait(false);
                NoStore(context);
                context.Response.SetETag(created.Subscription);
                return Results.Json(ShowWithSecret(created), statusCode: StatusCodes.Status201Created);
            })
            .RequirePermission(permission)
            .EolentOperation(Module, prefix + "SubscriptionsCreate", tenancy, subscriptionEntity, $"Subscribe an https address to events of {whose}. The answer holds the signing secret, the only time it is shown; a private, loopback or link-local address is refused.")
            .Accepts<CreateWebhookSubscription>("application/json")
            .EmitsETag()
            .Produces<WebhookSubscriptionWithSecretResponse>(StatusCodes.Status201Created);

        if (!host)
        {
            endpoints.MapGet(subscriptions + "/" + subscriptionId, async (HttpContext context, WebhookAdministration admin) =>
                {
                    var subscription = await admin.GetAsync(host, Id(context, idName), context.RequestAborted).ConfigureAwait(false);
                    NoStore(context);
                    context.Response.SetETag(subscription);
                    return Results.Json(Show(subscription));
                })
                .RequirePermission(permission)
                .EolentOperation(Module, prefix + "SubscriptionsGet", tenancy, subscriptionEntity, "One webhook subscription of the current tenant; its secret is never shown.")
                .EmitsETag()
                .Produces<WebhookSubscriptionResponse>(StatusCodes.Status200OK);

            endpoints.MapPatch(subscriptions + "/" + subscriptionId, async (HttpContext context, WebhookAdministration admin) =>
                {
                    var subscription = await admin.GetAsync(host, Id(context, idName), context.RequestAborted).ConfigureAwait(false);
                    context.Request.CheckIfMatch(subscription);
                    var patch = await ReadAsync<JsonElement>(context).ConfigureAwait(false);
                    if (patch.ValueKind != JsonValueKind.Object)
                    {
                        throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
                    }

                    var url = patch.TryGetProperty("url", out var u) ? (u.ValueKind == JsonValueKind.String ? u.GetString() : throw Invalid("/url")) : null;
                    var types = patch.TryGetProperty("eventTypes", out var t) ? (t.ValueKind == JsonValueKind.Array ? t.EnumerateArray().Select(static e => e.ValueKind == JsonValueKind.String ? e.GetString()! : string.Empty).ToList() : throw Invalid("/eventTypes")) : null;
                    bool? active = patch.TryGetProperty("active", out var a) ? (a.ValueKind is JsonValueKind.True or JsonValueKind.False ? a.GetBoolean() : throw Invalid("/active")) : null;
                    var updated = await admin.UpdateAsync(subscription, url, types, active, context.RequestAborted).ConfigureAwait(false);
                    NoStore(context);
                    context.Response.SetETag(updated);
                    return Results.Json(Show(updated));
                })
                .RequirePermission(permission)
                .EolentOperation(Module, prefix + "SubscriptionsUpdate", tenancy, subscriptionEntity, "Change the address, the event types or the state of a webhook subscription (JSON Merge Patch); setting active to true starts its failure period again.")
                .Accepts<UpdateWebhookSubscription>("application/merge-patch+json", "application/json")
                .RequiresIfMatch()
                .EmitsETag()
                .Produces<WebhookSubscriptionResponse>(StatusCodes.Status200OK);
        }

        endpoints.MapDelete(subscriptions + "/" + subscriptionId, async (HttpContext context, WebhookAdministration admin) =>
            {
                await admin.DeleteAsync(host, Id(context, idName), context.RequestAborted).ConfigureAwait(false);
                return Results.NoContent();
            })
            .RequirePermission(permission)
            .EolentOperation(Module, prefix + "SubscriptionsDelete", tenancy, subscriptionEntity, $"Remove a webhook subscription of {whose} with its deliveries.")
            .Produces(StatusCodes.Status204NoContent);

        endpoints.MapPost(subscriptions + "/" + subscriptionId + "/actions/rotate-secret", async (HttpContext context, WebhookAdministration admin) =>
            {
                var rotated = await admin.RotateAsync(host, Id(context, idName), context.RequestAborted).ConfigureAwait(false);
                NoStore(context);
                context.Response.SetETag(rotated.Subscription);
                return Results.Json(ShowWithSecret(rotated));
            })
            .RequirePermission(permission)
            .EolentOperation(Module, prefix + "SubscriptionsRotateSecret", tenancy, subscriptionEntity, "Generate a new signing secret, shown once in the answer; the previous one stays valid for the rotation overlap, and requests carry both signatures meanwhile.")
            .EmitsETag()
            .Produces<WebhookSubscriptionWithSecretResponse>(StatusCodes.Status200OK);

        endpoints.MapGet(deliveries, (HttpContext context, WebhookAdministration admin, ListCursorCodec codec) => ListDeliveriesAsync(context, admin, codec, host))
            .RequirePermission(permission)
            .EolentOperation(Module, prefix + "DeliveriesList", tenancy, deliveryEntity, $"The deliveries of the webhook subscriptions of {whose}, newest first.")
            .EolentList(DeliverySpec)
            .Produces<WebhookDeliveryListResponse>(StatusCodes.Status200OK);

        endpoints.MapPost(deliveries + "/" + deliveryId + "/actions/resend", async (HttpContext context, WebhookAdministration admin) =>
            {
                var delivery = await admin.ResendAsync(host, Id(context, deliveryId.Trim('{', '}')), context.RequestAborted).ConfigureAwait(false);
                return Results.Json(Show(delivery), statusCode: StatusCodes.Status202Accepted);
            })
            .RequirePermission(permission)
            .EolentOperation(Module, prefix + "DeliveriesResend", tenancy, deliveryEntity, "Send a delivery again, with the same webhook-id; its retry period starts again.")
            .Produces<WebhookDeliveryResponse>(StatusCodes.Status202Accepted);
    }

    private static async Task<IResult> ListDeliveriesAsync(HttpContext context, WebhookAdministration admin, ListCursorCodec codec, bool host)
    {
        var request = ListQueryParser.Parse(context.Request, DeliverySpec);
        var purpose = host ? "webhooks-host-deliveries" : "webhooks-deliveries";
        WebhookDeliveryPosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(purpose, request, request.Cursor);
            after = position.Count == 2
                && DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
                && Guid.TryParse(position[1], out var id)
                    ? new WebhookDeliveryPosition(at, id)
                    : throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
        }

        IReadOnlyList<Guid> subscriptions = request.Equal.TryGetValue("subscriptionId", out var ids) ? [.. ids.Cast<Guid>()] : [];
        var statuses = new List<WebhookDeliveryStatus>();
        foreach (var status in request.Equal.TryGetValue("status", out var values) ? values.Cast<string>() : [])
        {
            statuses.Add(Enum.TryParse<WebhookDeliveryStatus>(status, ignoreCase: true, out var parsed) && status.All(char.IsAsciiLetterLower)
                ? parsed
                : throw new EolentValidationException([ValidationItem.InvalidParameter("filter[status]")]));
        }

        if (request.Sort[0] is { Descending: false })
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        var page = await admin.ListDeliveriesAsync(host, subscriptions, statuses, request.Limit, after, context.RequestAborted).ConfigureAwait(false);
        var next = page.HasMore && page.Items.Count > 0
            ? codec.Encode(purpose, request, [page.Items[^1].CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), page.Items[^1].Id.ToString()])
            : null;
        NoStore(context);
        return Results.Json(new WebhookDeliveryListResponse([.. page.Items.Select(Show)], next));
    }

    // An empty body has no fields (the operation's own validation answers 400); a body that is not JSON is malformed (400). Neither ends in a 500.
    private static async Task<T?> ReadAsync<T>(HttpContext context)
    {
        if (context.Request.ContentLength is 0)
        {
            return default;
        }

        try
        {
            return await JsonSerializer.DeserializeAsync<T>(context.Request.Body, JsonOptions, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }
    }

    private static Guid Id(HttpContext context, string name)
        => Guid.TryParse(context.Request.RouteValues[name] as string, out var id) ? id : throw EolentException.NotFound();

    private static EolentValidationException Invalid(string pointer) => new([new ValidationItem("Eolent.Validation.Invalid", pointer)]);

    private static void NoStore(HttpContext context) => context.Response.Headers.CacheControl = "private, no-store";

    private static WebhookSubscriptionResponse Show(IWebhookSubscription s)
        => new(s.Id, s.Url, WebhookEventTypes.Read(s.EventTypes), s.Active, s.SecretSetAt, s.CreatedAt, s.Version);

    private static WebhookSubscriptionWithSecretResponse ShowWithSecret(SubscriptionWithSecret created)
    {
        var s = created.Subscription;
        return new(s.Id, s.Url, WebhookEventTypes.Read(s.EventTypes), s.Active, s.SecretSetAt, s.CreatedAt, s.Version, created.Secret);
    }

    private static WebhookDeliveryResponse Show(WebhookDeliveryView d)
        => new(d.Id, d.SubscriptionId, d.EventId, d.EventType, d.Status.ToString().ToLowerInvariant(), d.Attempts, d.CreatedAt, d.LastAttemptAt, d.NextAttemptAt, d.LastStatus, d.LastError);
}

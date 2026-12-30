using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.AspNetCore;

/// <summary>A property of a record that holds the id of another record, so that its history can give that record's name (spec/history.md section 3.4).</summary>
public sealed class HistoryReference
{
    /// <summary>The property as the API writes it (<c>customerId</c>).</summary>
    public required string Property { get; init; }

    /// <summary>The permission to read the linked record (<c>Sales.Customers.Read</c>): without it the id is given alone.</summary>
    public required string ReadPermission { get; init; }

    /// <summary>The permission to restore the linked record, when it is soft-deletable: who holds it also gets the name of a deleted one.</summary>
    public string? RestorePermission { get; init; }

    /// <summary>The manifest entity whose entries hold the property, when it is not the record itself (a lines entity).</summary>
    public string? Entity { get; init; }

    /// <summary>
    /// The names of those of these records that the caller sees, by id: the query runs through the data layer, so that the tenant and record access apply. The flag says whether deleted records are included.
    /// </summary>
    public required Func<HttpContext, IReadOnlyCollection<Guid>, bool, Task<IReadOnlyDictionary<Guid, string>>> Names { get; init; }
}

/// <summary>What the module of an entity with <c>history</c> says about its history operation (spec/history.md).</summary>
public sealed class RecordHistory
{
    /// <summary>The manifest name of the module (<c>sales</c>).</summary>
    public required string Module { get; init; }

    /// <summary>The manifest entity (<c>Order</c>).</summary>
    public required string Entity { get; init; }

    /// <summary>The path of one record, with its id as the only parameter (<c>/api/v1/orders/{orderId}</c>); the history is under it.</summary>
    public required string RecordPath { get; init; }

    /// <summary>What the operation id starts with (<c>salesOrders</c>): <c>History</c> follows.</summary>
    public required string OperationPrefix { get; init; }

    /// <summary>The permission of the history (<c>Sales.Orders.ReadHistory</c>).</summary>
    public required string HistoryPermission { get; init; }

    /// <summary>The permission of the record's read (<c>Sales.Orders.Read</c>), needed too.</summary>
    public required string ReadPermission { get; init; }

    /// <summary>
    /// Whether the caller can read the record with this id, by the rules of its read: tenant, soft delete and record access (<c>EolentDbContext.HasRecordAsync</c>). A record that it does not find is <c>404</c>.
    /// </summary>
    public required Func<HttpContext, Guid, Task<bool>> Exists { get; init; }

    /// <summary>The properties that hold the id of another record.</summary>
    public IReadOnlyList<HistoryReference> References { get; init; } = [];

    /// <summary>The properties that hold the id of a person (<c>ownerUserId</c>).</summary>
    public IReadOnlyList<string> People { get; init; } = [];
}

/// <summary>Maps the history operation of an entity (spec/history.md).</summary>
public static class RecordHistoryEndpoints
{
    /// <summary>The entries of a page when the request says nothing.</summary>
    public const int DefaultLimit = 20;

    private static readonly string[] PeoplePermissions = ["Identity.People.Read", "Identity.Users.Read"];

    /// <summary>
    /// Maps <c>GET {RecordPath}/history</c>. The application needs the audit module, which offers <see cref="IRecordHistoryReader"/>, and <c>AddEolentListQueries()</c> for the cursors.
    /// </summary>
    public static IEndpointRouteBuilder MapRecordHistory(this IEndpointRouteBuilder endpoints, RecordHistory history)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(history);
        var start = history.RecordPath.IndexOf('{', StringComparison.Ordinal);
        var end = history.RecordPath.IndexOf('}', StringComparison.Ordinal);
        if (start < 0 || end < start)
        {
            throw new ArgumentException("The record path must have its id as a route parameter.", nameof(history));
        }

        // Not in an application with no module at all: the manifest test maps the endpoints in one to write the manifest from the code.
        if (endpoints.ServiceProvider.GetService<IModuleCatalog>()?.Manifests.Count > 0 && endpoints.ServiceProvider.GetService<IServiceProviderIsService>()?.IsService(typeof(IRecordHistoryReader)) == false)
        {
            throw new InvalidOperationException($"{history.Entity} has a history, which is read from the audit log: add the audit module (modules.AddModule(new AuditModule()) and services.AddEolentAudit()).");
        }

        var parameter = history.RecordPath[(start + 1)..end];
        var route = endpoints.MapGet(history.RecordPath + "/history", (Func<HttpContext, Task<IResult>>)(http => ReadAsync(http, history, http.GetRouteValue(parameter) as string)));
        route.RequirePermission(history.HistoryPermission);
        route.WithMetadata(new AlsoRequiresPermissionAttribute(history.ReadPermission));
        route.EolentOperation(history.Module, history.OperationPrefix + "History", Tenancy.TenantScoped, history.Entity, "Who changed the record and when, newest first.");
        route.WithMetadata(
            new EolentQueryParameterAttribute("limit", "integer", "The entries of a page, 1 to 200; 20 when absent."),
            new EolentQueryParameterAttribute("cursor", "string", "The nextCursor of the previous page."));
        route.ProducesSchema(StatusCodes.Status200OK, PageSchema());
        return endpoints;
    }

    private static async Task<IResult> ReadAsync(HttpContext http, RecordHistory history, string? text)
    {
        // A value that is not a UUID names nothing, like an id of another tenant: the same 404. The record is found before the query is looked at.
        if (!Guid.TryParse(text, out var id) || !await history.Exists(http, id).ConfigureAwait(false))
        {
            throw EolentException.NotFound();
        }

        var (limit, cursor) = Query(http.Request);
        var codec = http.RequestServices.GetRequiredService<ListCursorCodec>();
        var request = new ListRequest { Limit = limit, Cursor = cursor, Sort = [new ListSort("occurredAt", Descending: true)] };
        // A cursor belongs to one operation and one record.
        var purpose = $"history|{history.OperationPrefix}|{id:D}";
        var after = cursor is null ? null : Position(codec.Decode(purpose, request, cursor));
        var manifest = http.RequestServices.GetRequiredService<IModuleCatalog>().Manifests.First(m => m.Name == history.Module);
        var prefix = ManifestNaming.PascalModule(history.Module) + ".";
        var page = await http.RequestServices.GetRequiredService<IRecordHistoryReader>().ReadAsync(prefix + history.Entity, id.ToString("D"), limit, after, http.RequestAborted).ConfigureAwait(false);
        var items = page.Items.Select(static e => JsonNode.Parse(e.Json)!.AsObject()).ToList();

        var sensitive = manifest.Entities.ToDictionary(e => prefix + e.Name, static e => e.SensitiveProperties, StringComparer.Ordinal);
        var people = await PeopleNamesAsync(http, history, items).ConfigureAwait(false);
        var linked = await LinkedNamesAsync(http, history, prefix, items).ConfigureAwait(false);
        var response = new JsonObject
        {
            ["items"] = new JsonArray([.. items.Select(entry => Item(entry, history, prefix, sensitive, people, linked))]),
            ["nextCursor"] = page.HasMore && page.Items.Count > 0
                ? codec.Encode(purpose, request, [page.Items[^1].OccurredAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), page.Items[^1].Id.ToString()])
                : null,
        };
        http.Response.Headers.CacheControl = "private, no-store";
        return Results.Json(response);
    }

    private static (int Limit, string? Cursor) Query(HttpRequest request)
    {
        var problems = new List<ValidationItem>();
        var limit = DefaultLimit;
        string? cursor = null;
        foreach (var (name, values) in request.Query)
        {
            var value = values.Count == 1 ? values[0] : null;
            if (string.Equals(name, "limit", StringComparison.Ordinal) && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed is >= 1 and <= ListQueryParser.MaxLimit)
            {
                limit = parsed;
            }
            else if (string.Equals(name, "cursor", StringComparison.Ordinal) && !string.IsNullOrEmpty(value))
            {
                cursor = value;
            }
            else
            {
                problems.Add(ValidationItem.InvalidParameter(name));
            }
        }

        return problems.Count > 0 ? throw new EolentValidationException(problems) : (limit, cursor);
    }

    private static HistoryPosition Position(IReadOnlyList<string> position)
        => position.Count == 2
            && DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
            && Guid.TryParse(position[1], out var id)
                ? new HistoryPosition(at, id)
                : throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);

    private static async Task<bool> HasAsync(HttpContext http, string permission)
    {
        var caller = http.RequestServices.GetRequiredService<ICallerAccessor>().Current ?? throw EolentException.Unauthenticated();
        return await http.RequestServices.GetRequiredService<IPermissionChecker>().HasAsync(caller, permission, http.RequestAborted).ConfigureAwait(false);
    }

    // The names are looked up now and only for a caller who may see them; the name an entry of the log carries is never used.
    private static async Task<IReadOnlyDictionary<Guid, string>> PeopleNamesAsync(HttpContext http, RecordHistory history, List<JsonObject> items)
    {
        var empty = new Dictionary<Guid, string>();
        if (http.RequestServices.GetService<IPersonNames>() is not { } names)
        {
            return empty;
        }

        var may = false;
        foreach (var permission in PeoplePermissions)
        {
            may = may || await HasAsync(http, permission).ConfigureAwait(false);
        }

        if (!may)
        {
            return empty;
        }

        var ids = new HashSet<Guid>();
        foreach (var item in items)
        {
            Add(ids, item["actor"]?["id"]);
            Add(ids, item["onBehalfOf"]?["id"]);
            foreach (var change in Changes(item).Where(c => history.People.Contains(Property(c), StringComparer.Ordinal)))
            {
                Add(ids, change["old"]);
                Add(ids, change["new"]);
            }
        }

        var found = await names.GetAsync(ids, http.RequestAborted).ConfigureAwait(false);
        // A display name that holds "@" is an address and is not given.
        return found.Where(static n => !n.Value.Contains('@', StringComparison.Ordinal)).ToDictionary();
    }

    private static async Task<Dictionary<string, IReadOnlyDictionary<Guid, string>>> LinkedNamesAsync(HttpContext http, RecordHistory history, string prefix, List<JsonObject> items)
    {
        var result = new Dictionary<string, IReadOnlyDictionary<Guid, string>>(StringComparer.Ordinal);
        foreach (var reference in history.References)
        {
            var type = prefix + (reference.Entity ?? history.Entity);
            var ids = new HashSet<Guid>();
            foreach (var change in items.Where(i => TypeOf(i) == type).SelectMany(Changes).Where(c => Property(c) == reference.Property))
            {
                Add(ids, change["old"]);
                Add(ids, change["new"]);
            }

            if (ids.Count == 0 || !await HasAsync(http, reference.ReadPermission).ConfigureAwait(false))
            {
                continue;
            }

            var deleted = reference.RestorePermission is { } restore && await HasAsync(http, restore).ConfigureAwait(false);
            result[type + "/" + reference.Property] = await reference.Names(http, ids, deleted).ConfigureAwait(false);
        }

        return result;
    }

    // Only what spec/history.md section 3.2 lists: the trace id, the client, the operation and the tenant are not shown.
    private static JsonObject Item(
        JsonObject entry,
        RecordHistory history,
        string prefix,
        Dictionary<string, IReadOnlyList<string>> sensitive,
        IReadOnlyDictionary<Guid, string> people,
        Dictionary<string, IReadOnlyDictionary<Guid, string>> linked)
    {
        var item = new JsonObject();
        Copy(entry, item, "id");
        Copy(entry, item, "occurredAt");
        Actor(entry, item, "actor", people);
        Actor(entry, item, "onBehalfOf", people);
        Copy(entry, item, "kind");
        Copy(entry, item, "action");
        Copy(entry, item, "resource");
        Copy(entry, item, "parent");
        var type = TypeOf(entry) ?? prefix + history.Entity;
        var secrets = sensitive.GetValueOrDefault(type) ?? [];
        if (entry["changes"] is JsonArray)
        {
            item["changes"] = new JsonArray([.. Changes(entry).Select(change => Change(change, history, type, secrets, people, linked))]);
        }

        Copy(entry, item, "changesTruncated");
        Copy(entry, item, "count");
        return item;
    }

    // A value that the log recorded as redacted stays so, and so does one of a property that is sensitive under the manifest loaded now.
    private static JsonObject Change(
        JsonObject change,
        RecordHistory history,
        string type,
        IReadOnlyList<string> sensitive,
        IReadOnlyDictionary<Guid, string> people,
        Dictionary<string, IReadOnlyDictionary<Guid, string>> linked)
    {
        var property = Property(change);
        if (change["redacted"]?.GetValue<bool>() == true || AuditRedaction.IsSecret(property, sensitive))
        {
            return new JsonObject { ["path"] = change["path"]!.DeepClone(), ["redacted"] = true };
        }

        var shown = new JsonObject();
        Copy(change, shown, "path");
        CopyValue(change, shown, "old");
        CopyValue(change, shown, "new");
        var names = history.People.Contains(property, StringComparer.Ordinal) ? people : linked.GetValueOrDefault(type + "/" + property);
        if (names is not null)
        {
            Name(change["old"], shown, "oldName", names);
            Name(change["new"], shown, "newName", names);
        }

        return shown;
    }

    private static void Actor(JsonObject entry, JsonObject item, string property, IReadOnlyDictionary<Guid, string> people)
    {
        if (entry[property] is not JsonObject actor)
        {
            return;
        }

        var shown = new JsonObject();
        Copy(actor, shown, "type");
        Copy(actor, shown, "id");
        Copy(actor, shown, "level");
        Name(actor["id"], shown, "name", people);
        item[property] = shown;
    }

    private static void Name(JsonNode? id, JsonObject into, string property, IReadOnlyDictionary<Guid, string> names)
    {
        if (id is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var key) && names.TryGetValue(key, out var name))
        {
            into[property] = name;
        }
    }

    private static void Add(HashSet<Guid> ids, JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id))
        {
            ids.Add(id);
        }
    }

    private static void Copy(JsonObject from, JsonObject to, string property)
    {
        if (from[property] is { } value)
        {
            to[property] = value.DeepClone();
        }
    }

    // The old and new value of a change keep a JSON null: it says that the property was or became empty.
    private static void CopyValue(JsonObject from, JsonObject to, string property)
    {
        if (from.TryGetPropertyValue(property, out var value))
        {
            to[property] = value?.DeepClone();
        }
    }

    private static string? TypeOf(JsonObject entry) => entry["resource"]?["type"]?.GetValue<string>();

    private static IEnumerable<JsonObject> Changes(JsonObject entry) => entry["changes"] is JsonArray changes ? changes.OfType<JsonObject>() : [];

    // The property a change is of: the first segment of its JSON pointer.
    private static string Property(JsonObject change) => change["path"]?.GetValue<string>().Split('/') is [_, var first, ..] ? first : string.Empty;

    private static JsonObject PageSchema()
    {
        static JsonObject Text(string? format = null) => format is null ? new JsonObject { ["type"] = "string" } : new JsonObject { ["type"] = "string", ["format"] = format };
        static JsonObject Person() => new()
        {
            ["type"] = "object",
            ["required"] = new JsonArray("type"),
            ["properties"] = new JsonObject { ["type"] = Text(), ["id"] = Text("uuid"), ["level"] = Text(), ["name"] = Text() },
        };
        static JsonObject Record() => new()
        {
            ["type"] = "object",
            ["required"] = new JsonArray("type"),
            ["properties"] = new JsonObject { ["type"] = Text(), ["id"] = Text() },
        };

        return new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("items", "nextCursor"),
            ["properties"] = new JsonObject
            {
                ["items"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["required"] = new JsonArray("id", "occurredAt", "actor", "kind", "resource"),
                        ["properties"] = new JsonObject
                        {
                            ["id"] = Text("uuid"),
                            ["occurredAt"] = Text("date-time"),
                            ["actor"] = Person(),
                            ["onBehalfOf"] = Person(),
                            ["kind"] = Text(),
                            ["action"] = Text(),
                            ["resource"] = Record(),
                            ["parent"] = Record(),
                            ["changes"] = new JsonObject
                            {
                                ["type"] = "array",
                                ["items"] = new JsonObject
                                {
                                    ["type"] = "object",
                                    ["required"] = new JsonArray("path"),
                                    ["properties"] = new JsonObject
                                    {
                                        ["path"] = Text(),
                                        ["old"] = new JsonObject(),
                                        ["new"] = new JsonObject(),
                                        ["oldName"] = Text(),
                                        ["newName"] = Text(),
                                        ["redacted"] = new JsonObject { ["type"] = "boolean" },
                                    },
                                },
                            },
                            ["changesTruncated"] = new JsonObject { ["type"] = "boolean" },
                            ["count"] = new JsonObject { ["type"] = "integer" },
                        },
                    },
                },
                ["nextCursor"] = new JsonObject { ["type"] = new JsonArray("string", "null") },
            },
        };
    }
}

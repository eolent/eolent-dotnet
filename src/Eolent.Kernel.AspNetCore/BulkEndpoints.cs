using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Localization;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace Eolent.Kernel.AspNetCore;

/// <summary>Maps the operations over several records of an entity (spec/many-rows.md).</summary>
public static class BulkEndpoints
{
    /// <summary>The setting of the operator that limits the records of one request (<c>Eolent__Bulk__MaxRecords</c>).</summary>
    public const string MaxRecordsKey = "Eolent:Bulk:MaxRecords";

    /// <summary>The limit when the operator sets none.</summary>
    public const int DefaultMaxRecords = 200;

    /// <summary>The highest limit the operator may set.</summary>
    public const int HighestMaxRecords = 1000;

    /// <summary>The most items of <c>errors</c> in an answer.</summary>
    public const int MaxErrors = 1000;

    private const string NotFound = "Eolent.NotFound";
    private const string Invalid = "Eolent.Validation.Invalid";

    /// <summary>
    /// Maps <c>POST {collection}/actions/delete-many</c>, <c>change-many</c> and <c>restore-many</c>, those that <paramref name="bulk"/> gives. Each needs the permission of many and the permission of the
    /// operation for one record, and accepts an <c>Idempotency-Key</c>. The manifest entity must declare <c>bulk</c>.
    /// </summary>
    public static IEndpointRouteBuilder MapBulk(this IEndpointRouteBuilder endpoints, BulkActions bulk)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(bulk);
        CheckManifest(endpoints.ServiceProvider.GetRequiredService<IModuleCatalog>(), bulk);
        var limit = endpoints.ServiceProvider.GetService<IConfiguration>()?.GetValue<int?>(MaxRecordsKey) ?? DefaultMaxRecords;
        if (limit is < 1 or > HighestMaxRecords)
        {
            throw new InvalidOperationException($"{MaxRecordsKey} is {limit}; it must be between 1 and {HighestMaxRecords} (spec/many-rows.md section 6).");
        }

        if (bulk.Delete is { } delete)
        {
            Map(endpoints, bulk, limit, "delete-many", "DeleteMany", delete.ManyPermission, delete.Permission, null,
                static (bulk, services, item, _, token) => bulk.Delete!.Run(services, item.Id, item.Version!, token),
                "Delete several records, all of them or none. A wrong record is reported in errors, with 200.");
        }

        if (bulk.Change is { } change)
        {
            Map(endpoints, bulk, limit, "change-many", "ChangeMany", change.ManyPermission, change.Permission, change,
                static async (bulk, services, item, set, token) => await bulk.Change!.Run(services, item.Id, item.Version!, set, token).ConfigureAwait(false),
                "Give several records the same values, all of them or none. A wrong record is reported in errors, with 200.");
        }

        if (bulk.Restore is { } restore)
        {
            Map(endpoints, bulk, limit, "restore-many", "RestoreMany", restore.ManyPermission, restore.Permission, null,
                static async (bulk, services, item, _, token) => await bulk.Restore!.Run(services, item.Id, item.Version!, token).ConfigureAwait(false),
                "Restore several deleted records, all of them or none. A wrong record is reported in errors, with 200.");
        }

        return endpoints;
    }

    private delegate Task<string?> One(BulkActions bulk, IServiceProvider services, BulkItem item, JsonElement set, CancellationToken cancellationToken);

    private static void Map(IEndpointRouteBuilder endpoints, BulkActions bulk, int limit, string action, string operation, string manyPermission, string permission, BulkChange? change, One one, string summary)
    {
        var route = endpoints.MapPost(bulk.CollectionPath + "/actions/" + action, (Func<HttpContext, Task<IResult>>)(http => RunAsync(http, bulk, limit, action, change, one)));
        route.RequirePermission(manyPermission);
        route.WithMetadata(new AlsoRequiresPermissionAttribute(permission));
        route.EolentOperation(bulk.Module, bulk.OperationPrefix + operation, Tenancy.TenantScoped, bulk.Entity, summary);
        var json = endpoints.ServiceProvider.GetService<IOptions<HttpJsonOptions>>()?.Value.SerializerOptions ?? JsonSerializerOptions.Web;
        route.WithMetadata(new EolentRequestSchemaAttribute(RequestSchema(change, json)));
        route.Produces<BulkResponse>(StatusCodes.Status200OK);
        route.Idempotent();
    }

    private static void CheckManifest(IModuleCatalog catalog, BulkActions bulk)
    {
        // As for an import: an application with no module at all only reads the endpoints, to write the operations of the manifest.
        if (catalog.Manifests.Count == 0)
        {
            return;
        }

        var manifest = catalog.Find(bulk.Module) ?? throw new InvalidOperationException($"The module \"{bulk.Module}\" of the operations over many records is not installed.");
        if (!manifest.Entities.Any(e => e.Name == bulk.Entity && e.Bulk))
        {
            throw new InvalidOperationException($"The entity \"{bulk.Entity}\" of the module \"{bulk.Module}\" does not declare bulk in the manifest.");
        }

        var needed = new[] { bulk.Delete?.ManyPermission, bulk.Change?.ManyPermission, bulk.Restore?.ManyPermission };
        foreach (var permission in needed.OfType<string>().Where(p => !manifest.Permissions.Any(d => d.Name == p && d.Scope == PermissionScope.Tenant)))
        {
            throw new InvalidOperationException($"The module \"{bulk.Module}\" declares no tenant permission \"{permission}\".");
        }
    }

    private static List<JsonPropertyInfo> Listed(BulkChange change, JsonSerializerOptions json)
        => [.. json.GetTypeInfo(change.Request).Properties.Where(p => p.Get is not null && !change.Excluded.Any(e => string.Equals(e, p.Name, StringComparison.OrdinalIgnoreCase)))];

    private static JsonObject RequestSchema(BulkChange? change, JsonSerializerOptions json)
    {
        var item = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("id", "version"),
            ["properties"] = new JsonObject { ["id"] = new JsonObject { ["type"] = "string" }, ["version"] = new JsonObject { ["type"] = "string" } },
        };
        var properties = new JsonObject { ["items"] = new JsonObject { ["type"] = "array", ["minItems"] = 1, ["items"] = item } };
        var required = new JsonArray("items");
        if (change is not null)
        {
            var listed = Listed(change, json).Select(static p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var all = OpenApiDocument.SchemaOf(change.Request) as JsonObject;
            var set = new JsonObject();
            foreach (var (name, schema) in all?["properties"] as JsonObject ?? [])
            {
                if (listed.Contains(name))
                {
                    set[name] = schema?.DeepClone();
                }
            }

            properties["set"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = false, ["minProperties"] = 1, ["properties"] = set };
            required.Add("set");
        }

        return new JsonObject { ["type"] = "object", ["required"] = required, ["properties"] = properties };
    }

    private static async Task<IResult> RunAsync(HttpContext http, BulkActions bulk, int limit, string action, BulkChange? change, One one)
    {
        var services = http.RequestServices;
        var json = services.GetService<IOptions<HttpJsonOptions>>()?.Value.SerializerOptions ?? JsonSerializerOptions.Web;
        var (items, set) = Read(await http.Request.ReadJsonBodyAsync<JsonElement>(http.RequestAborted).ConfigureAwait(false), limit, change, json);
        var response = await RunBatchAsync(bulk, action, items, set, (item, provider, token) => one(bulk, provider, item, set, token), services, http.RequestAborted).ConfigureAwait(false);
        var unit = services.GetRequiredService<IUnitOfWork>();

        // Nothing was kept, but the claim of an Idempotency-Key still has to be saved so that this answer can be stored.
        if (response.Errors.Count > 0)
        {
            await unit.CommitAsync(http.RequestAborted).ConfigureAwait(false);
            response = response with { Errors = await LocalizeAsync(http, response.Errors).ConfigureAwait(false) };
        }

        return Results.Ok(response);
    }

    // All records or none, in one transaction, with what each wrong one is; the answer's errors have no detail yet.
    internal static async Task<BulkResponse> RunBatchAsync(BulkActions bulk, string action, IReadOnlyList<BulkItem> items, JsonElement set, Func<BulkItem, IServiceProvider, CancellationToken, Task<string?>> one, IServiceProvider services, CancellationToken cancellationToken)
    {
        var fields = set.ValueKind != JsonValueKind.Object ? [] : set.EnumerateObject().Select(static p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unit = services.GetRequiredService<IUnitOfWork>();
        return await unit.ExecuteBatchAsync(
            async (batch, token) =>
            {
                var done = new List<BulkItem>(items.Count);
                var errors = new List<BulkRowError>();
                for (var i = 0; i < items.Count; i++)
                {
                    var (row, item) = (i + 1, items[i]);
                    try
                    {
                        await batch.RunAsync(async t => done.Add(new BulkItem(item.Id, await one(item, services, t).ConfigureAwait(false))), token).ConfigureAwait(false);
                    }
                    catch (EolentValidationException exception)
                    {
                        foreach (var failure in exception.Items)
                        {
                            errors.Add(new BulkRowError(row, item.Id, failure.Code, Field(failure.BodyPath, fields)) { Arguments = failure.Arguments });
                        }
                    }
                    catch (UniqueViolationException)
                    {
                        errors.Add(new BulkRowError(row, item.Id, "Eolent.Duplicate"));
                    }
                    catch (EolentException exception) when (exception.Status is >= 400 and < 500)
                    {
                        // A record that the caller sees but may not write answers as one that is not there (spec/many-rows.md section 3).
                        var hidden = exception.Status == StatusCodes.Status404NotFound || exception.Code == "Eolent.Forbidden";
                        errors.Add(hidden ? new BulkRowError(row, item.Id, NotFound) : new BulkRowError(row, item.Id, exception.Code) { Arguments = exception.Arguments });
                    }
                }

                if (errors.Count > 0)
                {
                    var truncated = errors.Count > MaxErrors;
                    return new BulkResponse(0, [], truncated ? errors[..MaxErrors] : errors, truncated);
                }

                services.GetService<IAuditTrail>()?.RecordMany(bulk.Module, bulk.Entity, action, done.Count);
                await unit.CommitAsync(token).ConfigureAwait(false);
                return new BulkResponse(done.Count, done, []);
            },
            static answer => answer.Errors.Count == 0,
            cancellationToken).ConfigureAwait(false);
    }

    // The property of set that a JSON Pointer of the update is about, when set carries it.
    private static string? Field(string? pointer, IReadOnlyCollection<string> fields)
    {
        if (pointer is not ['/', ..])
        {
            return null;
        }

        var name = pointer[1..].Split('/')[0].Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
        return fields.FirstOrDefault(f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase));
    }

    // What is wrong with the request as a whole (spec/many-rows.md section 2); what is wrong with a record is in the answer.
    private static (IReadOnlyList<BulkItem> Items, JsonElement Set) Read(JsonElement body, int limit, BulkChange? change, JsonSerializerOptions json)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }

        var problems = new List<ValidationItem>();
        var items = ReadItems(body, limit, problems);
        var set = default(JsonElement);
        if (change is not null)
        {
            if (!body.TryGetProperty("set", out set) || set.ValueKind == JsonValueKind.Null || (set.ValueKind == JsonValueKind.Object && !set.EnumerateObject().Any()))
            {
                problems.Add(ValidationItem.Required("/set"));
            }
            else if (set.ValueKind != JsonValueKind.Object)
            {
                problems.Add(ValidationItem.Invalid("/set"));
            }
            else
            {
                CheckSet(set, Listed(change, json), json, problems);
            }
        }

        return problems.Count > 0 ? throw new EolentValidationException(problems) : (items, set);
    }

    private static List<BulkItem> ReadItems(JsonElement body, int limit, List<ValidationItem> problems)
    {
        var items = new List<BulkItem>();
        if (!body.TryGetProperty("items", out var source) || source.ValueKind == JsonValueKind.Null || (source.ValueKind == JsonValueKind.Array && source.GetArrayLength() == 0))
        {
            problems.Add(ValidationItem.Required("/items"));
        }
        else if (source.ValueKind != JsonValueKind.Array)
        {
            problems.Add(ValidationItem.Invalid("/items"));
        }
        else if (source.GetArrayLength() > limit)
        {
            problems.Add(new ValidationItem("Eolent.Validation.OutOfRange", "/items"));
        }
        else if (source.EnumerateArray().Any(static i => i.ValueKind != JsonValueKind.Object))
        {
            problems.Add(ValidationItem.Invalid("/items"));
        }
        else
        {
            var found = problems.Count;
            var index = 0;
            foreach (var element in source.EnumerateArray())
            {
                var id = Text(element, "id", index, problems);
                var version = Text(element, "version", index, problems);
                items.Add(new BulkItem(id ?? string.Empty, version));
                index++;
            }

            if (problems.Count == found)
            {
                var repeated = items.GroupBy(static i => i.Id, StringComparer.OrdinalIgnoreCase).Where(static g => g.Count() > 1).Select(static g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                problems.AddRange(items.Select(static (item, i) => (item, i)).Where(r => repeated.Contains(r.item.Id)).Select(static r => new ValidationItem("Eolent.Validation.Duplicate", $"/items/{r.i}/id")));
            }
        }

        return items;
    }

    private static string? Text(JsonElement item, string name, int index, List<ValidationItem> problems)
    {
        if (!item.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null || (value.ValueKind == JsonValueKind.String && value.GetString()!.Length == 0))
        {
            problems.Add(ValidationItem.Required($"/items/{index}/{name}"));
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            problems.Add(ValidationItem.Invalid($"/items/{index}/{name}"));
            return null;
        }

        return value.GetString();
    }

    // Only listed properties, each of the type of the update request; what the values may be is the update's to say, record by record.
    private static void CheckSet(JsonElement set, List<JsonPropertyInfo> listed, JsonSerializerOptions json, List<ValidationItem> problems)
    {
        foreach (var property in set.EnumerateObject())
        {
            var declared = listed.Find(p => string.Equals(p.Name, property.Name, StringComparison.Ordinal));
            var pointer = "/set/" + property.Name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
            if (declared is null)
            {
                problems.Add(new ValidationItem("Eolent.Validation.UnknownValue", pointer));
            }
            else if (property.Value.ValueKind != JsonValueKind.Null)
            {
                try
                {
                    property.Value.Deserialize(json.GetTypeInfo(declared.PropertyType));
                }
                catch (JsonException)
                {
                    problems.Add(new ValidationItem(Invalid, pointer));
                }
            }
        }
    }

    private static async Task<IReadOnlyList<BulkRowError>> LocalizeAsync(HttpContext http, IReadOnlyList<BulkRowError> errors)
    {
        if (http.RequestServices.GetService<IMessageLocalizer>() is not { } localizer || http.RequestServices.GetService<LocalizationContextFactory>() is not { } factory)
        {
            return errors;
        }

        var context = await factory.CreateAsync(http.Request.Headers.AcceptLanguage.ToString(), http.RequestAborted).ConfigureAwait(false);
        // Not found has no detail: nothing may tell its cases apart.
        return [.. errors.Select(e => e.Code == NotFound ? e : e with { Detail = localizer.Localize(e.Code + ".Detail", context, e.Arguments ?? new Dictionary<string, object?>())?.Text })];
    }
}

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using Eolent.Kernel.Idempotency;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.AspNetCore;

/// <summary>What <c>info</c> of the OpenAPI description says: the application's own API, not the specification (spec/api-conventions.md section 8).</summary>
public sealed class OpenApiOptions
{
    /// <summary>The title of the API.</summary>
    public string Title { get; set; } = "Eolent API";

    /// <summary>The version of the application's own API.</summary>
    public string Version { get; set; } = "1.0.0";

    /// <summary>Whether the description is also refused when a module's manifest <c>operations</c> do not match the operations its code declares (<see cref="ManifestOperations.Check"/>). On by default.</summary>
    public bool CheckManifests { get; set; } = true;
}

/// <summary>
/// Builds the OpenAPI 3.1 description of the operations of the installed modules (spec/api-conventions.md): every endpoint declared with <c>EolentOperation</c> becomes an operation with its
/// <c>operationId</c>, the module as tag, <c>x-eolent-permission</c>, <c>x-eolent-feature</c>, <c>x-eolent-tenancy</c>, the bearer security, the list parameters and extensions, and the problem
/// responses. The description is generated from the code; nothing in it is written by hand.
/// </summary>
public static class OpenApiDocument
{
    private static readonly JsonSchemaExporterOptions ExporterOptions = new()
    {
        TreatNullObliviousAsNonNullable = true,
        TransformSchemaNode = static (context, schema) =>
        {
            // Money and currencies have converters of their own, so the exporter cannot see their shape: describe it as the converters write it.
            var type = Nullable.GetUnderlyingType(context.TypeInfo.Type) ?? context.TypeInfo.Type;
            if (type == typeof(Eolent.Kernel.Monetary.Money))
            {
                return new JsonObject
                {
                    ["type"] = "object",
                    ["description"] = "An amount of money. The amount is a decimal number as a string, with at least the decimals of the currency.",
                    ["properties"] = new JsonObject
                    {
                        ["amount"] = new JsonObject { ["type"] = "string", ["pattern"] = "^-?[0-9]+(\\.[0-9]+)?$" },
                        ["currency"] = new JsonObject { ["type"] = "string", ["pattern"] = "^[A-Z]{3}$" },
                    },
                    ["required"] = new JsonArray("amount", "currency"),
                    ["additionalProperties"] = false,
                };
            }

            // A JSON field is an object of any shape (spec/api-conventions.md section 4).
            if (type == typeof(Eolent.Kernel.Domain.JsonField))
            {
                return new JsonObject
                {
                    ["type"] = context.PropertyInfo is { IsGetNullable: true } ? new JsonArray("object", "null") : JsonValue.Create("object"),
                    ["additionalProperties"] = true,
                };
            }

            OmitOptionalFromRequired(context, schema);
            DescribePattern(context, schema);
            return type == typeof(Eolent.Kernel.Monetary.Currency) ? new JsonObject { ["type"] = "string", ["pattern"] = "^[A-Z]{3}$", ["description"] = "An ISO 4217 currency code." } : schema;
        },
    };

    // The pattern that a property of a record declares with [RegularExpression], such as the digits of a 64-bit number that is a string (spec/api-conventions.md section 4).
    private static void DescribePattern(JsonSchemaExporterContext context, JsonNode schema)
    {
        if (schema is JsonObject node
            && context.PropertyInfo?.AttributeProvider?.GetCustomAttributes(typeof(RegularExpressionAttribute), true) is [RegularExpressionAttribute declared, ..])
        {
            node["pattern"] = declared.Pattern;
        }
    }

    // A property that is left out of the answer when it is null (JsonIgnore WhenWritingNull or WhenWritingDefault) is not always written, so the description does not list it as required
    // (spec/api-conventions.md section 4); its type keeps null, because the same property may be written as null by another implementation.
    private static void OmitOptionalFromRequired(JsonSchemaExporterContext context, JsonNode schema)
    {
        if (schema is not JsonObject { } node || node["required"] is not JsonArray required)
        {
            return;
        }

        var omitted = context.TypeInfo.Properties
            .Where(static p => p.AttributeProvider?.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), true)
                .OfType<System.Text.Json.Serialization.JsonIgnoreAttribute>()
                .Any(static a => a.Condition is System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull or System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault) == true)
            .Select(static p => p.Name)
            .ToHashSet(StringComparer.Ordinal);
        if (omitted.Count == 0)
        {
            return;
        }

        var kept = required.Select(static r => r?.GetValue<string>()).Where(r => r is not null && !omitted.Contains(r)).ToList();
        if (kept.Count == 0)
        {
            node.Remove("required");
        }
        else
        {
            node["required"] = new JsonArray([.. kept.Select(static r => (JsonNode?)JsonValue.Create(r))]);
        }
    }

    private static readonly JsonSerializerOptions SchemaOptions = new(JsonSerializerDefaults.Web) { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(), NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict };

    /// <summary>The operations of an endpoint data source: the same list the manifest <c>operations</c> are generated from.</summary>
    public static IReadOnlyList<DeclaredOperation> Operations(IEnumerable<EndpointDataSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var found = new List<DeclaredOperation>();
        foreach (var endpoint in sources.SelectMany(static s => s.Endpoints).OfType<RouteEndpoint>())
        {
            if (endpoint.Metadata.GetMetadata<EolentOperationAttribute>() is not { } operation)
            {
                continue;
            }

            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
            var method = methods is { Count: > 0 } ? methods[0] : "GET";
            found.Add(new DeclaredOperation(
                operation.Module,
                operation.OperationId,
                method.ToUpperInvariant(),
                PathOf(endpoint.RoutePattern),
                operation.Summary,
                endpoint.Metadata.GetMetadata<RequirePermissionAttribute>()?.Permission,
                endpoint.Metadata.GetMetadata<RequireFeatureAttribute>()?.Feature,
                operation.Tenancy,
                operation.Entity,
                endpoint));
        }

        return [.. found.OrderBy(static o => o.Path, StringComparer.Ordinal).ThenBy(static o => o.Method, StringComparer.Ordinal)];
    }

    /// <summary>Builds the description.</summary>
    public static JsonObject Build(IEnumerable<EndpointDataSource> sources, OpenApiOptions options) => Build(sources, options, null);

    /// <summary>
    /// Which operations the host serves, as the <c>include</c> of <see cref="Build(IEnumerable{EndpointDataSource}, OpenApiOptions, Func{DeclaredOperation, bool}?)"/>: null (all of them) in a multi deployment; in a single
    /// deployment everything but its host-only operations (<see cref="HostOnlyOperations"/>, spec/tenancy.md section 2a). <c>MapEolentOpenApi</c> uses it, and so should a host that writes its description to a file
    /// (<c>--openapi=</c>), so the file and the served description agree.
    /// </summary>
    public static Func<DeclaredOperation, bool>? ServedOperations(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.GetService<Eolent.Kernel.Tenants.TenancyOptions>() is not { Mode: Eolent.Kernel.Tenants.TenancyMode.SingleTenant })
        {
            return null;
        }

        var permissions = services.GetService<Eolent.Kernel.Authorization.IPermissionCatalog>();
        return operation => !HostOnlyOperations.IsHostOnly(operation.Endpoint.Metadata, permissions);
    }

    /// <summary>Builds the description of the operations <paramref name="include"/> accepts (all when it is null; <see cref="ServedOperations"/> gives the one a host serves): a single deployment leaves out its host-only operations (<see cref="HostOnlyOperations"/>).</summary>
    public static JsonObject Build(IEnumerable<EndpointDataSource> sources, OpenApiOptions options, Func<DeclaredOperation, bool>? include)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(options);
        var paths = new JsonObject();
        foreach (var operation in Operations(sources).Where(o => include is null || include(o)))
        {
            var item = paths[operation.Path] as JsonObject ?? (JsonObject)(paths[operation.Path] = new JsonObject());
            item[operation.Method.ToLowerInvariant()] = Describe(operation);
        }

        return new JsonObject
        {
            ["openapi"] = "3.1.0",
            ["info"] = new JsonObject { ["title"] = options.Title, ["version"] = options.Version },
            ["paths"] = paths,
            ["components"] = new JsonObject
            {
                ["securitySchemes"] = new JsonObject { ["bearerAuth"] = new JsonObject { ["type"] = "http", ["scheme"] = "bearer" } },
                ["schemas"] = new JsonObject { ["Problem"] = ProblemSchema() },
            },
        };
    }

    // The schema of a body type. The type itself is never null (a body that is JSON null is not one), so the root is not made nullable; properties follow the nullable annotations of the type.
    internal static JsonNode SchemaOf(Type type)
    {
        var exported = JsonSchemaExporter.GetJsonSchemaAsNode(SchemaOptions, type, ExporterOptions);
        var schema = Inline(exported, exported, [string.Empty])!;
        if (schema is JsonObject { } root && root["type"] is JsonArray { Count: > 0 } kinds)
        {
            var remaining = kinds.Select(static k => k?.GetValue<string>()).Where(static k => k != "null").ToList();
            root["type"] = remaining.Count == 1 ? JsonValue.Create(remaining[0]) : new JsonArray([.. remaining.Select(static k => (JsonNode?)JsonValue.Create(k))]);
        }

        return schema;
    }

    // The exporter writes a type that occurs twice as a reference to its first place, relative to this schema. In the document such a reference would point at the document's root, so the referred schema is
    // written out in its place. A type that contains itself keeps the reference: it has no finite form here.
    private static JsonNode? Inline(JsonNode? node, JsonNode root, HashSet<string> open)
    {
        switch (node)
        {
            case JsonObject value when value["$ref"] is JsonValue reference && reference.GetValue<string>() is ['#', .. var pointer] && !open.Contains(pointer) && Find(root, pointer) is { } target:
                open.Add(pointer);
                var written = Inline(target, root, open);
                open.Remove(pointer);
                return written;
            case JsonObject value:
                return new JsonObject(value.Select(p => KeyValuePair.Create(p.Key, Inline(p.Value, root, open))));
            case JsonArray values:
                return new JsonArray([.. values.Select(v => Inline(v, root, open))]);
            default:
                return node?.DeepClone();
        }
    }

    // What a JSON Pointer (RFC 6901) names in the schema.
    private static JsonNode? Find(JsonNode root, string pointer)
    {
        JsonNode? node = root;
        foreach (var part in pointer.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = part.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            node = node switch
            {
                JsonObject value => value[name],
                JsonArray values when int.TryParse(name, System.Globalization.CultureInfo.InvariantCulture, out var index) && index < values.Count => values[index],
                _ => null,
            };
        }

        return node;
    }

    /// <summary>The content of a request body by content type: the schema of the type for each. A body of <c>application/merge-patch+json</c> (RFC 7396), and every body of a PATCH operation, has no required property, whatever the C# type of the body says: a PATCH reads any content type it accepts as a merge patch, so a partial body is valid in each. Another content type of another method keeps the required properties.</summary>
    internal static JsonObject BodyContentOf(IEnumerable<string> contentTypes, Type type, bool patch = false)
    {
        var content = new JsonObject();
        foreach (var contentType in contentTypes)
        {
            content[contentType] = new JsonObject { ["schema"] = BodySchemaOf(type, patch || string.Equals(contentType, "application/merge-patch+json", StringComparison.OrdinalIgnoreCase)) };
        }

        return content;
    }

    private static JsonObject Binary() => new() { ["type"] = "string", ["format"] = "binary" };

    private static JsonNode BodySchemaOf(Type type, bool mergePatch)
    {
        // Accepts<IFormFile>("multipart/form-data"): one file in the part "file".
        if (type == typeof(IFormFile))
        {
            return new JsonObject { ["type"] = "object", ["required"] = new JsonArray("file"), ["properties"] = new JsonObject { ["file"] = Binary() } };
        }

        var schema = SchemaOf(type);
        if (mergePatch && schema is JsonObject patch)
        {
            patch.Remove("required");
        }

        return schema;
    }

    private static string PathOf(RoutePattern pattern)
        => string.Concat(pattern.PathSegments.Select(static segment => "/" + string.Concat(segment.Parts.Select(static part => part switch
        {
            RoutePatternParameterPart parameter => "{" + parameter.Name + "}",
            RoutePatternLiteralPart literal => literal.Content,
            _ => string.Empty,
        }))));

    private static JsonObject Describe(DeclaredOperation operation)
    {
        var metadata = operation.Endpoint.Metadata;
        var secured = operation.Permission is not null || operation.Feature is not null || metadata.GetMetadata<AuthenticatedAttribute>() is not null;
        var description = new JsonObject
        {
            ["operationId"] = operation.OperationId,
            ["tags"] = new JsonArray(operation.Module),
        };
        if (operation.Summary is not null)
        {
            description["summary"] = operation.Summary;
        }

        if (operation.Permission is not null)
        {
            description["x-eolent-permission"] = operation.Permission;
        }

        if (operation.Feature is not null)
        {
            description["x-eolent-feature"] = operation.Feature;
        }

        description["x-eolent-tenancy"] = operation.Tenancy == Tenancy.None ? "none" : "tenantScoped";
        if (secured)
        {
            description["security"] = new JsonArray(new JsonObject { ["bearerAuth"] = new JsonArray() });
        }

        var parameters = new JsonArray();
        foreach (var parameter in operation.Endpoint.RoutePattern.Parameters)
        {
            var guid = parameter.ParameterPolicies.Any(static p => p.Content == "guid");
            var schema = new JsonObject { ["type"] = "string" };
            if (guid)
            {
                schema["format"] = "uuid";
            }

            parameters.Add(new JsonObject { ["name"] = parameter.Name, ["in"] = "path", ["required"] = true, ["schema"] = schema });
        }

        var list = metadata.GetMetadata<EolentListAttribute>()?.Spec;
        if (metadata.GetMetadata<EolentImportedAttribute>() is not null)
        {
            description["x-eolent-imported"] = true;
        }

        if (list is not null)
        {
            AddListParameters(parameters, description, list);
        }

        foreach (var declared in metadata.GetOrderedMetadata<EolentQueryParameterAttribute>())
        {
            if (parameters.Any(existing => existing is JsonObject known && string.Equals(known["in"]?.GetValue<string>(), "query", StringComparison.Ordinal) && string.Equals(known["name"]?.GetValue<string>(), declared.Name, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"The operation {operation.OperationId} declares the query parameter \"{declared.Name}\" twice.");
            }

            var schema = new JsonObject { ["type"] = declared.Type };
            if (declared.Format is not null)
            {
                schema["format"] = declared.Format;
            }

            var query = Query(declared.Name, schema);
            query["description"] = declared.Description;
            if (declared.Required)
            {
                query["required"] = true;
            }

            parameters.Add(query);
        }

        if (metadata.GetMetadata<EolentIdempotentAttribute>() is not null)
        {
            parameters.Add(new JsonObject { ["name"] = "Idempotency-Key", ["in"] = "header", ["required"] = false, ["description"] = "A key chosen by the client for this request: a repeated request with the same key and body returns the original response, the same key with another body is refused with 422.", ["schema"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = IdempotencyLimits.MaxKeyLength } });
        }

        if (metadata.GetMetadata<EolentWarnsAttribute>() is not null)
        {
            parameters.Add(new JsonObject { ["name"] = "Eolent-Confirm", ["in"] = "header", ["required"] = false, ["description"] = "The keys of the warnings that a person confirmed, comma-separated: the confirm values of the errors of the refusal. Send them only after asking the person.", ["schema"] = new JsonObject { ["type"] = "string" } });
        }

        if (metadata.GetMetadata<EolentIfMatchAttribute>() is not null)
        {
            // spec/api-conventions.md section 7: the header is declared as required so that generated clients send it.
            parameters.Add(new JsonObject { ["name"] = "If-Match", ["in"] = "header", ["required"] = true, ["description"] = "The version of the resource this change is based on, as a strong entity tag: the ETag of the resource.", ["schema"] = new JsonObject { ["type"] = "string" } });
        }

        if (metadata.GetMetadata<EolentContentLanguageAttribute>() is not null)
        {
            parameters.Add(Query(ContentLanguageQuery.Parameter, new JsonObject { ["type"] = "string" }));
        }

        if (parameters.Count > 0)
        {
            description["parameters"] = parameters;
        }

        // The body the endpoint accepts (Accepts<T>): required unless the endpoint says the body is optional.
        if (metadata.GetMetadata<IAcceptsMetadata>() is { RequestType: { } bodyType } accepts)
        {
            var content = BodyContentOf(accepts.ContentTypes, bodyType, operation.Method == "PATCH");

            description["requestBody"] = new JsonObject { ["required"] = !accepts.IsOptional, ["content"] = content };
        }

        if (metadata.GetMetadata<EolentRequestSchemaAttribute>() is { } request)
        {
            description["requestBody"] = new JsonObject { ["required"] = true, ["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = request.Schema.DeepClone() } } };
        }

        description["responses"] = Responses(operation, metadata, secured, list is not null);
        return description;
    }

    private static void AddListParameters(JsonArray parameters, JsonObject description, ListQuerySpec spec)
    {
        parameters.Add(Query("limit", new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = ListQueryParser.MaxLimit, ["default"] = ListQueryParser.DefaultLimit }));
        parameters.Add(Query("cursor", new JsonObject { ["type"] = "string" }));
        parameters.Add(Query("sort", new JsonObject { ["type"] = "string" }));
        parameters.Add(Query("includeTotal", new JsonObject { ["type"] = "boolean", ["default"] = false }));
        if (spec.Searchable)
        {
            parameters.Add(Query("q", new JsonObject { ["type"] = "string" }));
        }

        description["x-eolent-sortable"] = new JsonArray([.. spec.Sortable.Select(static s => (JsonNode)JsonValue.Create(s)!)]);
        description["x-eolent-filterable"] = new JsonArray([.. spec.Filterable.Select(static f => (JsonNode)JsonValue.Create(f.Name)!)]);
        description["x-eolent-searchable"] = spec.Searchable;
    }

    private static JsonObject Query(string name, JsonObject schema) => new() { ["name"] = name, ["in"] = "query", ["schema"] = schema };

    private static JsonObject Responses(DeclaredOperation operation, EndpointMetadataCollection metadata, bool secured, bool list)
    {
        var responses = new JsonObject();
        var produced = metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>().Where(static p => p.StatusCode is >= 200 and < 300).ToList();
        var written = metadata.GetOrderedMetadata<EolentResponseSchemaAttribute>().ToList();
        if (produced.Count == 0 && written.Count == 0)
        {
            // Only a GET has a success that can be assumed; every other operation declares its own (Produces), which OpenApiChecks requires.
            responses["200"] = new JsonObject { ["description"] = operation.Summary ?? "Success" };
        }

        foreach (var response in written)
        {
            responses[response.StatusCode.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
            {
                ["description"] = operation.Summary ?? "Success",
                ["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = response.Schema.DeepClone() } },
            };
        }

        foreach (var response in produced)
        {
            var entry = new JsonObject { ["description"] = operation.Summary ?? "Success" };
            if (response.Type == typeof(Stream))
            {
                // Content as it is stored (a download): the media type is that of the content, so the description names none unless the endpoint does.
                entry["content"] = new JsonObject { [response.ContentTypes.FirstOrDefault() ?? "*/*"] = new JsonObject { ["schema"] = Binary() } };
            }
            else if (response.Type is { } type && type != typeof(void))
            {
                entry["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = SchemaOf(type) } };
            }

            responses[response.StatusCode.ToString(System.Globalization.CultureInfo.InvariantCulture)] = entry;
        }

        if (list || operation.Endpoint.RoutePattern.Parameters.Count > 0 || operation.Tenancy == Tenancy.TenantScoped)
        {
            responses["400"] = ProblemResponse("The request is malformed or fails validation, or a tenant is required.");
        }

        if (metadata.GetMetadata<EolentETagAttribute>() is not null)
        {
            foreach (var (status, response) in responses.ToList())
            {
                if (status.StartsWith('2') && response is JsonObject success)
                {
                    success["headers"] = new JsonObject { ["ETag"] = new JsonObject { ["description"] = "The strong entity tag of the resource: its version in double quotes.", ["schema"] = new JsonObject { ["type"] = "string" } } };
                }
            }
        }

        var declaresUnprocessable = metadata.GetMetadata<EolentIdempotentAttribute>() is not null
            && metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>().Any(static p => p.StatusCode == StatusCodes.Status422UnprocessableEntity);
        if (metadata.GetMetadata<EolentIdempotentAttribute>() is not null)
        {
            // A 422 the endpoint declares itself (ProducesProblem(422), Produces<T>(422)) is built below from its declaration, with its schema; the reuse is added to its text there.
            if (!declaresUnprocessable)
            {
                responses["422"] = ProblemResponse(IdempotencyReuse);
            }

            responses["503"] = ProblemResponse("A request with the same Idempotency-Key is still being processed, or the service is unavailable; retry after the number of seconds in the Retry-After header.");
        }

        if (metadata.GetMetadata<EolentRetriesOnConflictAttribute>() is not null && !responses.ContainsKey("503"))
        {
            responses["503"] = ProblemResponse("Another writer changed the same resource in each of the attempts the service makes; retry after the number of seconds in the Retry-After header, or the service is unavailable.");
        }

        if (metadata.GetMetadata<EolentIfMatchAttribute>() is not null)
        {
            responses["412"] = ProblemResponse("If-Match does not match the current version of the resource.");
            responses["428"] = ProblemResponse("If-Match is required and missing.");
        }

        if (secured)
        {
            responses["401"] = ProblemResponse("Missing, invalid or expired credentials.");
        }

        if (operation.Permission is not null || operation.Feature is not null || operation.Tenancy == Tenancy.TenantScoped)
        {
            responses["403"] = ProblemResponse("The caller lacks the permission, the feature is off, or the tenant is suspended or does not match.");
        }

        if (operation.Endpoint.RoutePattern.Parameters.Count > 0)
        {
            responses["404"] = ProblemResponse("The resource does not exist or is not visible to the caller.");
        }

        // An error status the operation answers beyond the ones above, declared on the endpoint. ProducesProblem(status) gives a problem response (application/problem+json, the Problem schema); Produces<T>(status) keeps the schema of its own type, and Produces(status) has no body. Each is described by WithResponseDescription for its status, else by the operation's summary, which names when it happens. A status above already described keeps its description.
        foreach (var declared in metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>().Where(static p => p.StatusCode >= 400))
        {
            var key = declared.StatusCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (responses.ContainsKey(key))
            {
                continue;
            }

            var summary = metadata.GetOrderedMetadata<EolentResponseDescription>().LastOrDefault(d => d.StatusCode == declared.StatusCode)?.Description ?? operation.Summary ?? "The request failed.";
            if (declared.ContentTypes.Contains("application/problem+json", StringComparer.OrdinalIgnoreCase))
            {
                responses[key] = ProblemResponse(summary);
            }
            else if (declared.Type is { } type && type != typeof(void))
            {
                var contentType = declared.ContentTypes.FirstOrDefault() ?? "application/json";
                responses[key] = new JsonObject { ["description"] = summary, ["content"] = new JsonObject { [contentType] = new JsonObject { ["schema"] = SchemaOf(type) } } };
            }
            else
            {
                responses[key] = new JsonObject { ["description"] = summary };
            }
        }

        if (declaresUnprocessable && responses["422"] is JsonObject unprocessable)
        {
            unprocessable["description"] = $"{unprocessable["description"]?.GetValue<string>()?.TrimEnd('.')}. Also answered when the Idempotency-Key was used with a different request.";
        }

        return responses;
    }

    private const string IdempotencyReuse = "The Idempotency-Key was used with a different request.";

    private static JsonObject ProblemResponse(string description) => new()
    {
        ["description"] = description,
        ["content"] = new JsonObject { ["application/problem+json"] = new JsonObject { ["schema"] = new JsonObject { ["$ref"] = "#/components/schemas/Problem" } } },
    };

    private static JsonObject ProblemSchema() => new()
    {
        ["type"] = "object",
        ["required"] = new JsonArray("type", "title", "status", "code", "traceId"),
        ["properties"] = new JsonObject
        {
            ["type"] = new JsonObject { ["type"] = "string" },
            ["title"] = new JsonObject { ["type"] = "string" },
            ["status"] = new JsonObject { ["type"] = "integer" },
            ["detail"] = new JsonObject { ["type"] = "string" },
            ["instance"] = new JsonObject { ["type"] = "string" },
            ["code"] = new JsonObject { ["type"] = "string" },
            ["traceId"] = new JsonObject { ["type"] = "string" },
            ["errors"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "object" } },
            ["errorsTruncated"] = new JsonObject { ["type"] = "boolean" },
        },
        ["additionalProperties"] = true,
    };
}

/// <summary>An operation as declared in code, from which the description and the manifest <c>operations</c> are generated.</summary>
/// <param name="Module">The owning module.</param>
/// <param name="OperationId">The <c>operationId</c>.</param>
/// <param name="Method">The HTTP method, upper case.</param>
/// <param name="Path">The path with <c>{parameters}</c>.</param>
/// <param name="Summary">The sentence that describes it.</param>
/// <param name="Permission">The permission it needs.</param>
/// <param name="Feature">The feature that must be on.</param>
/// <param name="Tenancy">Its tenancy.</param>
/// <param name="Entity">The manifest entity it is about.</param>
/// <param name="Endpoint">The endpoint, for further metadata.</param>
public sealed record DeclaredOperation(string Module, string OperationId, string Method, string Path, string? Summary, string? Permission, string? Feature, Tenancy Tenancy, string? Entity, RouteEndpoint Endpoint);

/// <summary>The conformance checks of spec/api-conventions.md section 9 that the code can make on its own operations.</summary>
public static class OpenApiChecks
{
    /// <summary>
    /// An endpoint that the application itself mapped and opened to anyone (<c>AllowAnonymous()</c>), such as its login: its handler is a delegate of an assembly that holds no module and is not this one (the kernel's helpers that map for a module count as the module's). It is no operation of a module, so no manifest
    /// lists it and the description leaves it out. An endpoint that cannot be told apart (no handler method) counts as a module's.
    /// </summary>
    private static bool IsPublicEndpointOfTheHost(RouteEndpoint endpoint)
        // A minimal API handler is in the metadata; a plain RequestDelegate is the endpoint's own delegate.
        => endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null
            && (endpoint.Metadata.GetMetadata<MethodInfo>() ?? endpoint.RequestDelegate?.Method)?.DeclaringType?.Assembly is { } assembly
            && assembly != typeof(OpenApiChecks).Assembly
            && !assembly.GetTypes().Any(static type => !type.IsAbstract && typeof(IEolentModule).IsAssignableFrom(type));

    /// <summary>
    /// The problems of the endpoints themselves: an endpoint of a module under <c>/api/v1/</c> that is not declared with <c>EolentOperation</c> would be missing from the description (one that the host mapped with <c>AllowAnonymous()</c>, such as a login, is left out of it), and an operation
    /// mapped for more than one method would be described as one, so both are refused; then the problems of the declared operations.
    /// </summary>
    public static IReadOnlyList<string> Check(IEnumerable<EndpointDataSource> sources, IModuleCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var problems = new List<string>();
        foreach (var endpoint in sources.SelectMany(static s => s.Endpoints).OfType<RouteEndpoint>())
        {
            var path = endpoint.RoutePattern.RawText ?? string.Empty;
            var declared = endpoint.Metadata.GetMetadata<EolentOperationAttribute>();
            if (declared is null && path.StartsWith("/api/v1/", StringComparison.Ordinal) && !IsPublicEndpointOfTheHost(endpoint))
            {
                problems.Add($"the endpoint \"{path}\" is under /api/v1/ but is not declared with EolentOperation, so it would be missing from the description and the manifest (an endpoint of the application itself that anyone may call, such as a login, says AllowAnonymous())");
            }

            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
            if (declared is not null)
            {
                var statuses = endpoint.Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>().Where(static p => p.StatusCode is >= 200 and < 300).Select(static p => p.StatusCode)
                    .Concat(endpoint.Metadata.GetOrderedMetadata<EolentResponseSchemaAttribute>().Select(static p => p.StatusCode)).ToList();
                if (statuses.Count != statuses.Distinct().Count())
                {
                    problems.Add($"the operation \"{declared.OperationId}\" declares its success status more than once (Produces and ProducesSchema for the same code): declare each status once");
                }
            }

            // ConflictRetry runs the work in new scopes, so the Idempotency-Key claim taken in the request's scope would not be saved with the work: the key would protect nothing.
            if (declared is not null && endpoint.Metadata.GetMetadata<EolentRetriesOnConflictAttribute>() is not null && endpoint.Metadata.GetMetadata<EolentIdempotentAttribute>() is not null)
            {
                problems.Add($"the operation \"{declared.OperationId}\" is declared with both RetriesOnConflict and Idempotent: the work of a retried attempt runs in a new scope, so the claim of the Idempotency-Key is not saved with it; use one of them");
            }

            // With If-Match the 412 is the contract of the operation; a retry would hide the very conflict the client asked to be told about.
            if (declared is not null && endpoint.Metadata.GetMetadata<EolentRetriesOnConflictAttribute>() is not null && endpoint.Metadata.GetMetadata<EolentIfMatchAttribute>() is not null)
            {
                problems.Add($"the operation \"{declared.OperationId}\" is declared with both RetriesOnConflict and RequiresIfMatch: with a precondition the 412 is the contract, so use one of them");
            }

            if (declared is not null && methods is not { Count: 1 })
            {
                problems.Add($"the operation \"{declared.OperationId}\" is mapped for no method or for several: map one method per operation, so each has its own operationId");
            }

            // A GET answers 200 unless it says otherwise; any other operation says what it answers (201 for a create, 204 for a delete, 202 for work that goes on), or the description would guess.
            if (declared is not null && methods is { Count: 1 } && !string.Equals(methods[0], "GET", StringComparison.OrdinalIgnoreCase)
                && !endpoint.Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>().Any(static p => p.StatusCode is >= 200 and < 300)
                && endpoint.Metadata.GetOrderedMetadata<EolentResponseSchemaAttribute>().Count == 0)
            {
                problems.Add($"the operation \"{declared.OperationId}\" ({methods[0]}) does not declare its success status: add Produces(201), Produces(204), Produces<T>(..) or ProducesSchema(..)");
            }
        }

        problems.AddRange(Check(OpenApiDocument.Operations(sources), catalog));
        return problems;
    }

    /// <summary>The problems of <paramref name="operations"/> against <paramref name="catalog"/>; empty when they conform.</summary>
    public static IReadOnlyList<string> Check(IReadOnlyList<DeclaredOperation> operations, IModuleCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(operations);
        ArgumentNullException.ThrowIfNull(catalog);
        var problems = new List<string>();
        foreach (var duplicate in operations.GroupBy(static o => o.OperationId, StringComparer.Ordinal).Where(static g => g.Count() > 1))
        {
            problems.Add($"the operationId \"{duplicate.Key}\" is declared by more than one endpoint");
        }

        foreach (var duplicate in operations.GroupBy(static o => o.Method + " " + o.Path, StringComparer.Ordinal).Where(static g => g.Count() > 1))
        {
            problems.Add($"the method and path \"{duplicate.Key}\" are declared by more than one operation");
        }

        foreach (var operation in operations)
        {
            var subject = $"operation \"{operation.OperationId}\"";
            var manifest = catalog.Find(operation.Module);
            if (manifest is null)
            {
                problems.Add($"{subject} belongs to the module \"{operation.Module}\", which is not installed");
                continue;
            }

            if (!operation.OperationId.StartsWith(ManifestNaming.CamelModule(operation.Module), StringComparison.Ordinal) || operation.OperationId.Length <= ManifestNaming.CamelModule(operation.Module).Length
                || !char.IsUpper(operation.OperationId[ManifestNaming.CamelModule(operation.Module).Length]) || !operation.OperationId.All(char.IsAsciiLetterOrDigit))
            {
                problems.Add($"{subject} must be the module \"{ManifestNaming.CamelModule(operation.Module)}\" followed by PascalCase resource and action");
            }

            if (!operation.Path.StartsWith("/api/v1/", StringComparison.Ordinal) || operation.Path.Split('/').Any(static s => s.Length > 0 && !s.StartsWith('{') && !s.All(static c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')))
            {
                problems.Add($"{subject} has the path \"{operation.Path}\", which is not /api/v1/ followed by lower-case hyphenated segments");
            }

            if (operation.Path.Contains("{action", StringComparison.Ordinal) || operation.Path.Contains("{verb", StringComparison.Ordinal))
            {
                problems.Add($"{subject} has a templated verb in its path: every custom action is a literal path with its own operationId");
            }

            if (operation.Permission is not null && !manifest.Permissions.Any(p => p.Name == operation.Permission))
            {
                problems.Add($"{subject} needs the permission \"{operation.Permission}\", which the module \"{operation.Module}\" does not declare");
            }

            if (operation.Feature is not null && !manifest.Features.Any(f => f.Name == operation.Feature && f.ValueType == ManifestValueType.Boolean))
            {
                problems.Add($"{subject} is gated by the feature \"{operation.Feature}\", which the module \"{operation.Module}\" does not declare as a boolean");
            }

            if (operation.Feature is not null && operation.Tenancy == Tenancy.None)
            {
                problems.Add($"{subject} is gated by a feature but has no tenant: x-eolent-feature belongs on tenantScoped operations");
            }

            if (operation.Entity is not null && !manifest.Entities.Any(e => e.Name == operation.Entity))
            {
                problems.Add($"{subject} is about the entity \"{operation.Entity}\", which the module \"{operation.Module}\" does not declare");
            }
        }

        return problems;
    }
}

/// <summary>
/// The manifest <c>operations</c> of a module, generated from the operations declared in code (decision MF1: never hand-written), and the check that the manifest says what the code declares.
/// A module keeps the generated section in its <c>module.json</c> (the hub tooling and the other implementations read manifests, not code); <see cref="Update"/> writes it and <see cref="Check"/> fails the
/// build when it has drifted.
/// </summary>
public static class ManifestOperations
{
    /// <summary>The manifest <c>operations</c> of <paramref name="module"/>: one entry for each operation declared with <c>EolentOperation</c>, in path and method order.</summary>
    public static JsonArray Generate(IReadOnlyList<DeclaredOperation> operations, string module)
    {
        ArgumentNullException.ThrowIfNull(operations);
        ArgumentException.ThrowIfNullOrEmpty(module);
        var array = new JsonArray();
        foreach (var operation in operations.Where(o => o.Module == module))
        {
            var item = new JsonObject
            {
                ["operationId"] = operation.OperationId,
                ["method"] = operation.Method,
                ["path"] = operation.Path,
            };
            if (operation.Summary is not null)
            {
                item["description"] = operation.Summary;
            }

            if (operation.Permission is not null)
            {
                item["permission"] = operation.Permission;
            }

            if (operation.Feature is not null)
            {
                item["feature"] = operation.Feature;
            }

            item["tenancy"] = operation.Tenancy == Tenancy.None ? "none" : "tenantScoped";
            if (operation.Entity is not null)
            {
                item["entity"] = operation.Entity;
            }

            array.Add(item);
        }

        return array;
    }

    /// <summary>The differences between what each installed module's manifest lists as <c>operations</c> and what the code declares for it; empty when they agree.</summary>
    public static IReadOnlyList<string> Check(IReadOnlyList<DeclaredOperation> operations, IModuleCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(operations);
        ArgumentNullException.ThrowIfNull(catalog);
        var problems = new List<string>();
        foreach (var manifest in catalog.Manifests)
        {
            // A duplicate is a problem to report with the others, never an exception: OpenApiChecks reports it too, but this check also runs on its own.
            var generated = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var item in Generate(operations, manifest.Name).Select(static n => n!.AsObject()))
            {
                var duplicate = item["operationId"]!.GetValue<string>();
                if (!generated.TryAdd(duplicate, item))
                {
                    problems.Add($"the code declares the operation \"{duplicate}\" of \"{manifest.Name}\" more than once");
                }
            }

            var listed = new Dictionary<string, ManifestOperation>(StringComparer.Ordinal);
            foreach (var operation in manifest.Operations)
            {
                if (!listed.TryAdd(operation.OperationId, operation))
                {
                    problems.Add($"the manifest of \"{manifest.Name}\" lists the operation \"{operation.OperationId}\" more than once");
                }
            }
            foreach (var id in generated.Keys.Where(id => !listed.ContainsKey(id)))
            {
                problems.Add($"the module \"{manifest.Name}\" does not list the operation \"{id}\" that its code declares: regenerate the manifest operations (ManifestOperations.Update)");
            }

            foreach (var (id, operation) in listed)
            {
                if (!generated.TryGetValue(id, out var code))
                {
                    problems.Add($"the manifest of \"{manifest.Name}\" lists the operation \"{id}\" that its code does not declare: remove it, or declare it with EolentOperation");
                    continue;
                }

                var differences = new[]
                {
                    Differ("method", operation.Method.ToUpperInvariant(), code["method"]!.GetValue<string>()),
                    Differ("path", operation.Path, code["path"]!.GetValue<string>()),
                    Differ("description", operation.Description, code["description"]?.GetValue<string>()),
                    Differ("permission", operation.Permission, code["permission"]?.GetValue<string>()),
                    Differ("feature", operation.Feature, code["feature"]?.GetValue<string>()),
                    Differ("tenancy", operation.Tenancy == Tenancy.None ? "none" : "tenantScoped", code["tenancy"]!.GetValue<string>()),
                    Differ("entity", operation.Entity, code["entity"]?.GetValue<string>()),
                }.Where(static d => d is not null);
                foreach (var difference in differences)
                {
                    problems.Add($"the manifest of \"{manifest.Name}\" and the code disagree on the operation \"{id}\": {difference}; regenerate the manifest operations (ManifestOperations.Update)");
                }
            }
        }

        return problems;
    }

    /// <summary>
    /// Rewrites the <c>operations</c> of the manifest file at <paramref name="manifestPath"/> from the code. Every other property keeps its value and its place, but the file is parsed and written again with two-space indentation, so its formatting is normalised and comments are not kept. Returns true when the file changed. A module's tests
    /// call it when asked to update (for example with an environment variable) and otherwise fail on <see cref="Check"/>.
    /// </summary>
    public static bool Update(string manifestPath, IReadOnlyList<DeclaredOperation> operations, string module)
    {
        ArgumentException.ThrowIfNullOrEmpty(manifestPath);
        var text = System.IO.File.ReadAllText(manifestPath);
        var root = JsonNode.Parse(text)!.AsObject();
        var generated = Generate(operations, module);
        if (generated.Count == 0)
        {
            root.Remove("operations");
        }
        else
        {
            root["operations"] = generated;
        }

        var updated = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n";
        if (string.Equals(text.Replace("\r\n", "\n", StringComparison.Ordinal), updated, StringComparison.Ordinal))
        {
            return false;
        }

        System.IO.File.WriteAllText(manifestPath, updated);
        return true;
    }

    private static string? Differ(string what, string? manifest, string? code)
        => string.Equals(manifest, code, StringComparison.Ordinal) ? null : $"{what} is \"{manifest}\" in the manifest and \"{code}\" in the code";
}

/// <summary>Serves the description.</summary>
public static class OpenApiEndpoints
{
    /// <summary>
    /// Maps <c>GET /openapi/v1.json</c>: the OpenAPI 3.1 description of the operations declared with <c>EolentOperation</c>, public, and checked against the manifests when it is first built (an operation that
    /// does not conform makes the request fail with a 500 that names the problems in the log, and so does an endpoint under <c>/api/v1/</c> that is not declared). The description is built once and again
    /// only when the endpoints change. Call it after the operations are mapped.
    /// </summary>
    public static IEndpointConventionBuilder MapEolentOpenApi(this IEndpointRouteBuilder endpoints, Action<OpenApiOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var options = new OpenApiOptions();
        configure?.Invoke(options);
        // Built and checked once, and again only when the endpoints change.
        var gate = new object();
        (Microsoft.Extensions.Primitives.IChangeToken Token, string Json)? cached = null;
        return endpoints.MapGet("/openapi/v1.json", (HttpContext context) =>
        {
            var sources = context.RequestServices.GetRequiredService<EndpointDataSource>();
            string json;
            lock (gate)
            {
                if (cached is not { } current || current.Token.HasChanged)
                {
                    var catalog = context.RequestServices.GetRequiredService<IModuleCatalog>();
                    var problems = OpenApiChecks.Check([sources], catalog).ToList();
                    if (options.CheckManifests)
                    {
                        problems.AddRange(ManifestOperations.Check(OpenApiDocument.Operations([sources]), catalog));
                    }

                    if (problems.Count > 0)
                    {
                        throw new InvalidOperationException("The API description does not conform to spec/api-conventions.md: " + string.Join("; ", problems));
                    }

                    cached = (sources.GetChangeToken(), OpenApiDocument.Build([sources], options, OpenApiDocument.ServedOperations(context.RequestServices)).ToJsonString());
                }

                json = cached.Value.Json;
            }

            return Results.Text(json, "application/json");
        }).WithMetadata(new EolentTenancyAttribute(Tenancy.None));
    }
}

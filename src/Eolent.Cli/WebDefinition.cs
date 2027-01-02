using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Eolent.Cli;

/// <summary>What the screens call an entity and its fields (by their wire names), where the names do not read well.</summary>
internal sealed record ScreenLabels(string One, string Many, IReadOnlyDictionary<string, string> Fields);

/// <summary>
/// The entity definition that <c>@eolent/web</c> writes an entity's screens from (its <c>definition.schema.json</c>), with
/// the names this command line serves the entity under (docs/plans/web-delegation.md): the API path is the plural in
/// lower case, the id parameter the entity in lower case plus <c>Id</c>, the operation ids' prefix the module in camel case
/// plus the plural. <c>entity add</c> writes it to <c>src/&lt;Prefix&gt;.&lt;Module&gt;/entities/&lt;Entity&gt;.json</c>, with or without <c>--ui</c>.
/// </summary>
internal static class WebDefinition
{
    /// <summary>
    /// The version of the definition this command line writes: 2 (fixed values and a default on a string field, the plural of a reference's target, a required reference, the owner block of an owned entity). <c>@eolent/web</c> reads
    /// 1 and 2 from the release that reads 2; an older one refuses a version 2 definition with a message that names the version.
    /// </summary>
    public const int Version = 2;

    /// <summary>The first Eolent release whose <c>@eolent/web</c> has <c>collection-action</c>, the button of an action on the whole collection.</summary>
    public const string FirstCollectionActionRelease = "0.2.0-alpha.14";

    /// <summary>The first Eolent release whose <c>@eolent/web</c> reads definitions of version 2.</summary>
    public const string FirstVersion2Release = "0.2.0-alpha.7";

    /// <summary>
    /// The version of the definition the application's <c>@eolent/web</c> reads: 1 for an application of a release before <see cref="FirstVersion2Release"/> (its <c>@eolent/web</c> refuses 2),
    /// else <see cref="Version"/>. <c>EOLENT_WEB_PACKAGE</c> names a package of its own, which is taken to read the newest.
    /// </summary>
    public static int VersionFor(string applicationVersion)
        => WebTool.Environment("EOLENT_WEB_PACKAGE") is not { Length: > 0 } && WebTool.IsOlder(applicationVersion, FirstVersion2Release) ? 1 : Version;

    /// <summary>Whether the definition file at <paramref name="path"/> says that the entity's records carry files.</summary>
    public static bool HasAttachments(string path) => Has(path, "attachments");

    /// <summary>Whether the definition file at <paramref name="path"/> says that the entity has an import.</summary>
    public static bool HasImport(string path) => Has(path, "import");

    /// <summary>Whether the definition file at <paramref name="path"/> says that the entity has a history.</summary>
    public static bool HasHistory(string path) => Has(path, "history");

    /// <summary>The <c>change</c> list of the <c>bulk</c> block of the definition file at <paramref name="path"/>, or null when it has no such block.</summary>
    public static IReadOnlyList<string>? BulkOf(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (!document.RootElement.TryGetProperty("bulk", out var bulk) || bulk.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return bulk.TryGetProperty("change", out var change) && change.ValueKind == JsonValueKind.Array
                ? [.. change.EnumerateArray().Where(static n => n.ValueKind == JsonValueKind.String).Select(static n => n.GetString()!)]
                : [];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The definition with its <c>bulk</c> block (a definition that has one, or is of version 1, is left alone): the fields of the definition that <paramref name="shape"/> can set for many.
    /// </summary>
    public static string AddBulk(string json, BulkShape shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        if (JsonNode.Parse(json) is not JsonObject definition)
        {
            throw new InvalidOperationException("the definition is not a JSON object.");
        }

        if (definition["bulk"] is not null || definition["definitionVersion"]?.GetValue<int>() < 2)
        {
            return json;
        }

        var names = (definition["fields"] as JsonArray)?.OfType<JsonObject>().Select(static f => f["name"]?.GetValue<string>()).OfType<string>() ?? [];
        var change = BulkFields(shape, names);
        var bulk = new JsonObject();
        if (change.Count > 0)
        {
            bulk["change"] = new JsonArray([.. change.Select(static n => (JsonNode)JsonValue.Create(n))]);
        }

        definition["bulk"] = bulk;
        return definition.ToJsonString(new JsonSerializerOptions { WriteIndented = true, IndentSize = 2 }) + "\n";
    }

    /// <summary>Of the <paramref name="fields"/> of a definition, those that <c>change-many</c> may set.</summary>
    public static IReadOnlyList<string> BulkFields(BulkShape shape, IEnumerable<string> fields)
    {
        ArgumentNullException.ThrowIfNull(shape);
        var settable = shape.UpdatePermission is null ? [] : shape.Properties.Select(static p => p.Wire).ToHashSet(StringComparer.Ordinal);
        return [.. fields.Where(settable.Contains)];
    }

    private static bool Has(string path, string property)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The definition's file of an entity in a module's folder (<c>src/Acme.Tracker</c>).</summary>
    public static string PathOf(string moduleFolder, string entity) => Path.Combine(moduleFolder, "entities", entity + ".json");

    /// <summary>
    /// The definition of <paramref name="entity"/> as the file holds it (two-space indentation, a final newline), of <paramref name="version"/>: version 1 has no values, default or plural of a
    /// reference (the screens then show a text box and the referred record's id; the server still checks the values).
    /// </summary>
    public static string Text(string module, EntityDefinition entity, IReadOnlyDictionary<string, ReferenceTarget> targets, int version = Version, bool attachments = false, bool import = false, bool imported = false, bool createdAt = true, bool search = true, bool listFilters = true, IReadOnlyList<string>? sameRecordAs = null, string? display = null, IReadOnlyList<string>? columns = null, bool history = false, IReadOnlyList<string>? bulk = null, bool menu = true, ScreenLabels? labels = null)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(targets);
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, IndentSize = 2 }))
        {
            json.WriteStartObject();
            json.WriteNumber("definitionVersion", version);
            json.WriteString("module", module);
            json.WriteString("entity", entity.Name);
            json.WriteString("plural", entity.Plural);
            if (labels is not null)
            {
                json.WriteString("label", labels.One);
                json.WriteString("pluralLabel", labels.Many);
            }

            json.WriteString("apiPath", entity.Route.Segment);
            json.WriteString("idParam", entity.Route.IdParam);
            json.WriteString("operationPrefix", char.ToLowerInvariant(module[0]) + module[1..] + entity.Plural);
            // An imported entity says what names its rows, as its report does; else only an entity without a text field does (its key, or id for a short id), and with one the screens choose it from the fields.
            if ((display ?? entity.NameWithoutText) is { } named)
            {
                json.WriteString("display", named);
            }
            else if (entity.NumberField is { } number)
            {
                json.WriteString("display", number.Wire);
            }

            // The columns of the list after the one that names the record, where the owner of an imported table chose them.
            if (columns is not null)
            {
                json.WriteStartArray("columns");
                foreach (var column in columns)
                {
                    json.WriteStringValue(column);
                }

                json.WriteEndArray();
            }

            json.WriteStartArray("fields");
            // A server field is left out: the definition (version 2) has no read-only field yet, and the screens would put it into the create and edit forms. The API still answers it.
            // Version 2: the owner's property (a department's, which the client names) is the owner block's, not one of the user's fields: the screens add a department picker from it.
            var ownerName = entity.Owned is { } ownedRule && version >= 2 ? EntityDefinition.OwnerField(ownedRule).Name : null;
            foreach (var field in entity.Fields.Where(f => (f.Client || f.Numbered) && f.Name != ownerName))
            {
                json.WriteStartObject();
                json.WriteString("name", field.Wire);
                if (labels?.Fields.GetValueOrDefault(field.Wire) is { } label)
                {
                    json.WriteString("label", label);
                }

                json.WriteString("type", TypeName(field.Type));
                json.WriteBoolean("required", field.Required);
                // The places of an amount, so that the screens write 879.00, and no grouping for a number people use (an order number): 1238, not 1,238.
                if (version >= 2 && field.Type == FieldType.Decimal && field.Precision > 0)
                {
                    json.WriteNumber("scale", field.Scale);
                }

                if (version >= 2 && field.Type is FieldType.Int or FieldType.Long && (field.PeopleNumber || field.Name == entity.Key))
                {
                    json.WriteBoolean("grouping", false);
                }

                if (field.ReadOnly)
                {
                    json.WriteBoolean("readOnly", true);
                }

                if (field.Type is FieldType.String or FieldType.Json)
                {
                    json.WriteNumber("length", field.Length);
                }

                if (field.Numbered)
                {
                    json.WriteBoolean("readOnly", true);
                }

                if (field.Long)
                {
                    json.WriteBoolean("long", true);
                }

                // An add-on's record is a reference of the screens only: the backend keeps a plain guid. Version 1 has no module of a target, so no such reference.
                if ((field.Reference ?? (field.AddOn is not null && version >= 2 ? AddOnReference.Known[field.AddOn].Entity : null)) is { } referred)
                {
                    json.WriteString("reference", referred);
                }

                if (field.Values is not null && version >= 2)
                {
                    json.WriteStartArray("values");
                    foreach (var value in field.Values)
                    {
                        json.WriteStringValue(value);
                    }

                    json.WriteEndArray();
                }

                if (field.Default is not null && version >= 2)
                {
                    json.WriteString("default", field.Default);
                }

                json.WriteEndObject();
            }

            json.WriteEndArray();

            // The groups of the screens, in the order their first fields come in; titles that differ only in case are one group. A version 1 reader knows none.
            var groups = entity.ClientFields.Where(f => f.Group is not null && f.Name != ownerName && version >= 2)
                .GroupBy(static f => EntityDefinition.GroupName(f.Group!), StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (groups.Count > 0)
            {
                json.WriteStartArray("groups");
                foreach (var group in groups)
                {
                    json.WriteStartObject();
                    json.WriteString("name", group.Key);
                    json.WriteStartObject("title");
                    json.WriteString("en", group.First().Group);
                    json.WriteEndObject();
                    json.WriteStartArray("fields");
                    foreach (var member in group)
                    {
                        json.WriteStringValue(member.Wire);
                    }

                    json.WriteEndArray();
                    json.WriteEndObject();
                }

                json.WriteEndArray();
            }
            json.WriteBoolean("create", entity.Create);
            json.WriteBoolean("update", entity.Update);
            // An imported table: another application writes it too (spec/api-conventions.md section 8).
            if (imported)
            {
                json.WriteBoolean("externalChanges", true);
                // A list that does not filter by a reference has no section under the record it refers to.
                if (!listFilters)
                {
                    json.WriteBoolean("listFilters", false);
                }

                // The sections of the entities that refer to one of these are put under this record too.
                if (sameRecordAs is { Count: > 0 })
                {
                    json.WriteStartArray("sameRecordAs");
                    foreach (var name in sameRecordAs)
                    {
                        json.WriteStringValue(name);
                    }

                    json.WriteEndArray();
                }
            }

            if (!menu && version >= 2)
            {
                json.WriteBoolean("menu", false);
            }

            if (!createdAt)
            {
                json.WriteBoolean("createdAt", false);
            }

            json.WriteBoolean("delete", entity.Delete);
            json.WriteString("deletePermission", entity.DeletePermission);
            if (entity.SoftDelete)
            {
                // Only a soft entity says so: the screens (DL5) show Restore and Purge for it, and a definition without the property is what every earlier release wrote.
                json.WriteBoolean("softDelete", true);
            }

            json.WriteStartObject("references");
            foreach (var field in entity.Fields.Where(f => f.Reference is not null || (f.AddOn is not null && version >= 2 && (f.Client || f.Numbered))))
            {
                var target = field.AddOn is null ? targets.GetValueOrDefault(field.Name) : AddOnReference.Known[field.AddOn];
                if (target is null)
                {
                    continue;
                }

                json.WriteStartObject(field.Wire);
                json.WriteString("entity", target.Entity);
                if (target.Label is not null)
                {
                    json.WriteString("label", target.Label);
                }

                json.WriteString("apiPath", target.ApiPath);
                json.WriteString("idParam", target.IdParam);
                json.WriteString("display", target.Display);
                if (version >= 2)
                {
                    json.WriteString("plural", target.Plural);
                    if (target.Module is not null)
                    {
                        json.WriteString("module", target.Module);
                    }

                    if (target.Lookup)
                    {
                        json.WriteBoolean("lookup", true);
                    }

                    if (target.ReadPermission is not null)
                    {
                        json.WriteString("readPermission", target.ReadPermission);
                    }

                    if (!target.Page)
                    {
                        json.WriteBoolean("page", false);
                    }

                    if (target.Whole)
                    {
                        json.WriteBoolean("whole", true);
                    }
                }
                json.WriteEndObject();
            }

            json.WriteEndObject();
            // Version 2: the list takes q together with its filters, sorts and pages: the screens get the search box. A list made before answers a search by itself only.
            if (search && version >= 2)
            {
                json.WriteBoolean("search", true);
            }

            if (entity.Lookup && version >= 2)
            {
                json.WriteBoolean("lookup", true);
            }

            // Version 2: an owned entity's screens get the owner column, the Mine and All choice (for a person who holds ReadAll) and, for a department, its picker. The permissions are named by their last part.
            if (entity.Owned is { } rule && version >= 2)
            {
                json.WriteStartObject("owner");
                json.WriteString("rule", rule);
                json.WriteString("readAllPermission", "ReadAll");
                json.WriteString("writeAllPermission", "WriteAll");
                json.WriteEndObject();
            }

            // Version 2: the record's page gets a Files part (the entity's records carry files).
            if (attachments && version >= 2)
            {
                json.WriteBoolean("attachments", true);
            }

            // Version 2: the record's page gets a History part (GET .../{id}/history).
            if (history && version >= 2)
            {
                json.WriteBoolean("history", true);
            }

            // Version 2: the list can import rows (POST .../actions/import).
            if (import && version >= 2)
            {
                json.WriteBoolean("import", true);
                // The key by which a row that is there is skipped; without one, sending the rows again creates them again, which a screen warns of.
                if ((entity.Lookup ? "code" : entity.KeyField?.Wire) is { } importKey)
                {
                    json.WriteString("importKey", importKey);
                }
            }

            // Version 2, last so that a definition written again and one marked by `bulk add` are the same: the list's rows can be chosen, and `change` names the fields one value can be given to.
            if (bulk is not null && version >= 2)
            {
                json.WriteStartObject("bulk");
                if (bulk.Count > 0)
                {
                    json.WriteStartArray("change");
                    foreach (var name in bulk)
                    {
                        json.WriteStringValue(name);
                    }

                    json.WriteEndArray();
                }

                json.WriteEndObject();
            }

            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    /// <summary>
    /// The definition of a record with the <c>lines</c> block added (a definition that has one is left alone): what the screens need to edit the lines inside the record's form. The fields are
    /// written as the record's own, without the server's; <c>computed</c> and <c>totals</c> are the values that only the server writes, of a line and of the record.
    /// </summary>
    public static string AddLines(string json, LinesShape shape, string moduleFolder)
    {
        ArgumentNullException.ThrowIfNull(shape);
        if (System.Text.Json.Nodes.JsonNode.Parse(json) is not System.Text.Json.Nodes.JsonObject definition)
        {
            throw new InvalidOperationException("the definition is not a JSON object.");
        }

        if (definition["lines"] is not null)
        {
            return json;
        }

        var version = definition["definitionVersion"]?.GetValue<int>() ?? Version;
        var line = shape.Line;
        var targets = line.Fields.Where(static f => f.Reference is not null)
            .Select(f => (f.Name, Target: Target(moduleFolder, f.Reference!)))
            .Where(static t => t.Target is not null)
            .ToDictionary(static t => t.Name, static t => t.Target!, StringComparer.Ordinal);
        var own = System.Text.Json.Nodes.JsonNode.Parse(Text(shape.Module, line, targets, version))!.AsObject();
        var block = new System.Text.Json.Nodes.JsonObject
        {
            ["entity"] = line.Name,
            ["plural"] = line.Plural,
            ["apiPath"] = line.Route.Segment,
            ["parentProperty"] = shape.ParentIdWire,
            ["operationPrefix"] = shape.ModuleKey + line.Plural,
            ["fields"] = own["fields"]!.DeepClone(),
            ["references"] = own["references"]!.DeepClone(),
            ["computed"] = Computed(shape.Total is null ? null : "amount"),
            ["totals"] = Computed(shape.Total?.Wire),
        };
        definition["lines"] = block;
        return definition.ToJsonString(new JsonSerializerOptions { WriteIndented = true, IndentSize = 2 }) + "\n";
    }

    private static System.Text.Json.Nodes.JsonArray Computed(string? name)
        => name is null ? [] : [new System.Text.Json.Nodes.JsonObject { ["name"] = name, ["type"] = "decimal" }];

    /// <summary>
    /// The reference target <paramref name="target"/> as its own definition describes it (its plural, API path, id parameter
    /// and the field that names a row: the definition's <c>display</c> when it has one (an entity without a text field), else the first required text field, else the first text field, a field of fixed values only
    /// when there is no other), or null when the module has no definition of it (an entity made before definitions were
    /// written) or the file is not one.
    /// </summary>
    public static ReferenceTarget? Target(string moduleFolder, string target)
    {
        var path = PathOf(moduleFolder, target);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            var strings = root.GetProperty("fields").EnumerateArray()
                .Where(static f => f.GetProperty("type").GetString() == "string" && !(f.TryGetProperty("long", out var isLong) && isLong.ValueKind == JsonValueKind.True))
                .Select(static f => (Name: f.GetProperty("name").GetString()!, Required: f.GetProperty("required").GetBoolean(), Free: !f.TryGetProperty("values", out _)))
                .ToList();
            var texts = strings.Any(static f => f.Free) ? [.. strings.Where(static f => f.Free)] : strings;
            var display = root.TryGetProperty("display", out var stated) && stated.GetString() is { } said ? said : texts.FirstOrDefault(static f => f.Required).Name ?? texts.FirstOrDefault().Name;
            return display is null
                ? null
                : new ReferenceTarget(target, root.GetProperty("plural").GetString()!, root.GetProperty("apiPath").GetString()!, root.GetProperty("idParam").GetString()!, display,
                    root.TryGetProperty("lookup", out var lookup) && lookup.ValueKind == JsonValueKind.True,
                    Label: root.TryGetProperty("label", out var label) ? label.GetString() : null);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string TypeName(FieldType type) => type switch
    {
        FieldType.String => "string",
        FieldType.Int => "int",
        FieldType.Long => "long",
        FieldType.Decimal => "decimal",
        FieldType.Bool => "bool",
        FieldType.Date => "date",
        FieldType.DateTime => "datetime",
        FieldType.Guid => "guid",
        FieldType.Secret => "secret",
        FieldType.Json => "json",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "a field type the definition has no name for"),
    };
}

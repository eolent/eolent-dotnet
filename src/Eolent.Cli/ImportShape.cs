using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Eolent.Cli;

/// <summary>What a text in a row is matched with to name a linked record (hub spec/import.md section 4): the key of the linked entity, else what names its records.</summary>
internal enum ImportNameKind
{
    /// <summary>The field that names a row.</summary>
    Text,

    /// <summary>The unique key.</summary>
    Key,

    /// <summary>The code or the name of a lookup.</summary>
    Lookup,
}

/// <summary>The property of a linked entity that a text in a row is matched with.</summary>
internal sealed record ImportName(ImportNameKind Kind, string Property, FieldType Type, bool Optional);

/// <summary>A reference property of the create request (<c>PartnerId</c>): the entity it links to and how that one is named, or null when a row can only give the id.</summary>
internal sealed record ImportLink(string Property, string Target, ImportName? Name, bool Self)
{
    /// <summary>The wire name of the text property of a row: the property without <c>Id</c>.</summary>
    public string Text => char.ToLowerInvariant(Property[0]) + Property[1..^2];
}

/// <summary>The unique key of the entity: the property, its type, the parent it is unique within, and whether it is the code of a lookup.</summary>
internal sealed record ImportKeyShape(EntityField Field, EntityField? Parent, bool Lookup);

/// <summary>
/// What the import of an entity is made of, read from the entity's own files, so that <c>import add</c> works for an entity that an older command line generated and for one that a person has changed:
/// the create request and its validator, the unique index of the key, the checks of the referred rows in the service, and the secrets.
/// </summary>
/// <param name="Entity">The entity.</param>
/// <param name="Plural">Its plural.</param>
/// <param name="Fields">The properties of the create request.</param>
/// <param name="Key">The key, or null.</param>
/// <param name="Links">The properties that hold the id of a record of the module.</param>
/// <param name="Secrets">The properties that are secrets.</param>
/// <param name="Notes">What could not be read, for the person who runs the command.</param>
/// <param name="Route">Where its list and record are, as its endpoints map them.</param>
/// <param name="Department">For an entity owned by a department, its name as the record access rules know it (<c>module.Entity</c>), else null.</param>
internal sealed record ImportShape(string Entity, string Plural, IReadOnlyList<EntityField> Fields, ImportKeyShape? Key, IReadOnlyList<ImportLink> Links, IReadOnlyList<string> Secrets, IReadOnlyList<string> Notes, string? Department, ApiRoute Route)
{
    private static Regex Pattern(string pattern) => new(pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Reads the entity, or says why it cannot be imported. <paramref name="read"/> gives the text of a file of the module by its path relative to the module's folder, or null; the text has <c>\n</c> line ends.
    /// </summary>
    public static (ImportShape? Shape, string? Problem) Read(string ns, string module, string entity, Func<string, string?> read, IEnumerable<string> applicationFiles)
    {
        var endpoints = read($"{ns}.Api/{entity}Endpoints.cs");
        var service = read($"{ns}.Application/{entity}Service.cs");
        if (endpoints is null || service is null)
        {
            return (null, $"the module {module} has no entity {entity} (no {entity}Endpoints.cs and {entity}Service.cs): add it first with eolent entity add {entity} --module {module} --import");
        }

        var plural = Pattern("RequirePermission\\(\"" + Regex.Escape(module) + "\\.(?<plural>[A-Z][A-Za-z0-9]*)\\.Read\"\\)").Match(endpoints).Groups["plural"].Value;
        if (plural.Length == 0)
        {
            return (null, $"{entity}Endpoints.cs does not look like the endpoints of an entity made by eolent entity add (no Read permission): map the import by hand with endpoints.MapImport");
        }

        var route = ApiRoute.Read(endpoints, entity, plural);
        if (!Pattern($"MapPost\\(\\s*\"/api/v1/{route.Segment}\"").IsMatch(endpoints))
        {
            return (null, $"{entity} has no create operation, and an import creates records through it (an entity made with --no-create cannot be imported)");
        }

        if (!Pattern($@"\bCreateAsync\(\s*Create{entity}\s+\w+\s*,").IsMatch(service))
        {
            return (null, $"{entity}Service has no CreateAsync(Create{entity}, CancellationToken): map the import by hand with endpoints.MapImport");
        }

        if (service.Contains("ConflictRetry", StringComparison.Ordinal))
        {
            return (null, $"{entity}Service retries on conflicts (ConflictRetry), which an import refuses inside its batch: {entity} cannot be imported as it is");
        }

        var application = applicationFiles.Select(read).Where(static t => t is not null).Select(static t => t!).ToList();
        var parameters = application.Select(t => RecordParameters(t, "Create" + entity)).FirstOrDefault(static p => p is not null);
        var rules = application.FirstOrDefault(t => Pattern($@"class Create{entity}Validator\b").IsMatch(t));
        if (parameters is null || rules is null)
        {
            return (null, $"no record Create{entity}(...) with a class Create{entity}Validator in {ns}.Application: map the import by hand with endpoints.MapImport");
        }

        var infrastructure = read($"{ns}.Infrastructure/{entity}Store.cs") ?? string.Empty;
        var definition = Definition(read($"entities/{entity}.json"));
        var secretColumns = Pattern(@"SecretColumn (?<name>\w+) =").Matches(read($"{ns}.Application/{entity}Secrets.cs") ?? string.Empty).Select(static m => m.Groups["name"].Value)
            .Concat(definition.Secrets).ToHashSet(StringComparer.Ordinal);
        var fields = parameters.Select(p => Field(p.Type, p.Name, secretColumns.Contains(p.Name), rules, infrastructure)).ToList();
        if (fields.FirstOrDefault(static f => f.IsSecret && f.Required) is { } required)
        {
            return (null, $"{required.Name} of {entity} is a secret and required: a secret is never imported, so no row could be created");
        }

        var notes = new List<string>();
        var key = ReadKey(ns, entity, read, fields, notes);
        var links = new List<ImportLink>();
        foreach (var (property, target) in Referred(service, definition, parameters, entity))
        {
            if (!property.EndsWith("Id", StringComparison.Ordinal) || property.Length < 3)
            {
                notes.Add($"{property} links to a {target} but does not end in Id, so a row gives the id");
                continue;
            }

            var text = property[..^2];
            var name = fields.Any(f => string.Equals(f.Name, text, StringComparison.OrdinalIgnoreCase)) ? null : Named(ns, target, read);
            if (name is null)
            {
                notes.Add($"{property}: a {target} cannot be named by a text (it has no key and no text field that the command could read), so a row gives its id in {char.ToLowerInvariant(property[0]) + property[1..]}");
            }
            else if (name.Kind == ImportNameKind.Key && HasKeyWithin(read($"{ns}.Infrastructure/{target}Store.cs")))
            {
                notes.Add($"{property}: the key of a {target} is unique within its parent only, so a {text} that several parents have is Eolent.Validation.Ambiguous; such a row gives the id");
            }

            links.Add(new ImportLink(property, target, name, string.Equals(target, entity, StringComparison.Ordinal)));
        }

        // An entity owned by a department: its service chooses the department, and names the entity as the record access rules know it.
        var department = !links.Any(static l => l.Property == "DepartmentId") && fields.Any(static f => f.Name == "DepartmentId") && DepartmentChoice().Match(service) is { Success: true } choice
            ? choice.Groups["entity"].Value
            : null;
        if (department is not null && fields.Any(static f => f.Name == "Department"))
        {
            department = null;
            notes.Add("departmentId: the entity has a field department of its own, so a row gives the department's id");
        }

        return (new ImportShape(entity, plural, fields, key, links, [.. fields.Where(static f => f.IsSecret).Select(static f => f.Name)], notes, department, route), null);
    }

    private static Regex DepartmentChoice() => Pattern(@"ChooseDepartmentAsync\(\s*_departments,\s*""(?<entity>[^""]+)""");

    private static bool HasKeyWithin(string? store) => store is not null && UniqueIndex().Match(store).Groups["parent"].Success;

    private static Regex UniqueIndex() => Pattern(@"HasIndex\(static e => new \{ e\.TenantId, (?:e\.(?<parent>\w+), )?e\.(?<key>(?!LegacyId\b)\w+) \}\)\.IsUnique\(\)");

    private static bool IsLookup(string ns, string entity, Func<string, string?> read)
        => read($"{ns}.Application/{entity}Seed.cs") is not null || (read($"{ns}.Application/{entity}Service.cs")?.Contains("CodeTakenAsync(", StringComparison.Ordinal) ?? false);

    private static ImportKeyShape? ReadKey(string ns, string entity, Func<string, string?> read, List<EntityField> fields, List<string> notes)
    {
        if (IsLookup(ns, entity, read))
        {
            return fields.FirstOrDefault(static f => f.Name == "Code") is { } code ? new ImportKeyShape(code, null, true) : null;
        }

        var index = UniqueIndex().Match(read($"{ns}.Infrastructure/{entity}Store.cs") ?? string.Empty);
        if (!index.Success)
        {
            return null;
        }

        var key = fields.FirstOrDefault(f => f.Name == index.Groups["key"].Value);
        var parent = index.Groups["parent"].Success ? fields.FirstOrDefault(f => f.Name == index.Groups["parent"].Value) : null;
        if (key is null || (index.Groups["parent"].Success && parent is null))
        {
            notes.Add($"the unique index of {entity} holds a property that the create request does not have, so the import skips no row by it");
            return null;
        }

        return new ImportKeyShape(key, parent, false);
    }

    /// <summary>How a row of <paramref name="target"/> is named: the code or name of a lookup, else its key, else the field its own lookup answers with; null when neither can be read.</summary>
    private static ImportName? Named(string ns, string target, Func<string, string?> read)
    {
        var service = read($"{ns}.Application/{target}Service.cs");
        var domain = read($"{ns}.Domain/{target}.cs");
        if (service is null || domain is null)
        {
            return null;
        }

        if (IsLookup(ns, target, read))
        {
            return new ImportName(ImportNameKind.Lookup, "Name", FieldType.String, false);
        }

        var index = UniqueIndex().Match(read($"{ns}.Infrastructure/{target}Store.cs") ?? string.Empty);
        if (index.Success)
        {
            var type = Pattern($@"public (?<type>string|int|long|Guid)(?<optional>\?)? {index.Groups["key"].Value} \{{").Match(domain);
            return type.Success ? new ImportName(ImportNameKind.Key, index.Groups["key"].Value, TypeOf(type.Groups["type"].Value), type.Groups["optional"].Success) : null;
        }

        var info = Pattern($@"{target}Info Info\({target} entity\) => new\(entity\.Id, entity\.(?<name>\w+)(?<optional> \?\? string\.Empty)?\);").Match(service);
        return info.Success ? new ImportName(ImportNameKind.Text, info.Groups["name"].Value, FieldType.String, info.Groups["optional"].Success) : null;
    }

    // The checks the generator writes before a create: a lookup of another entity, or (a link to the same entity) the store. A field the definition calls a reference counts too.
    private static IEnumerable<(string Property, string Target)> Referred(string service, (IReadOnlyList<(string Wire, string Target)> References, IReadOnlyList<string> Secrets) definition, IReadOnlyList<(string Type, string Name)> parameters, string entity)
    {
        var lookups = Pattern(@"I(?<type>\w+)Lookup _(?<field>\w+);").Matches(service).ToDictionary(static m => m.Groups["field"].Value, static m => m.Groups["type"].Value, StringComparer.Ordinal);
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in Pattern(@"request\.(?<property>\w+) is \{ \} \w+ && await _(?<field>\w+)\.(?:GetAsync)\(").Matches(service))
        {
            var field = match.Groups["field"].Value;
            if (field == "store")
            {
                found[match.Groups["property"].Value] = entity;
            }
            else if (field.EndsWith("Lookup", StringComparison.Ordinal) && lookups.TryGetValue(field, out var target))
            {
                found[match.Groups["property"].Value] = target;
            }
            else if (lookups.TryGetValue(field, out var named))
            {
                found[match.Groups["property"].Value] = named;
            }
        }

        foreach (var (wire, target) in definition.References)
        {
            found.TryAdd(char.ToUpperInvariant(wire[0]) + wire[1..], target);
        }

        return parameters.Where(p => p.Type.TrimEnd('?') == "Guid" && found.ContainsKey(p.Name)).Select(p => (p.Name, found[p.Name]));
    }

    private static (IReadOnlyList<(string Wire, string Target)> References, IReadOnlyList<string> Secrets) Definition(string? json)
    {
        var references = new List<(string, string)>();
        var secrets = new List<string>();
        if (json is null)
        {
            return (references, secrets);
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            foreach (var field in document.RootElement.GetProperty("fields").EnumerateArray())
            {
                var name = field.GetProperty("name").GetString()!;
                // An add-on's record is no entity of the module: an import takes its id as it is.
                if (field.TryGetProperty("reference", out var reference) && !IsAddOn(document.RootElement, name))
                {
                    references.Add((name, reference.GetString()!));
                }

                if (field.GetProperty("type").GetString() == "secret")
                {
                    secrets.Add(char.ToUpperInvariant(name[0]) + name[1..]);
                }
            }
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // A definition that is not one says nothing: the code is what counts.
        }

        return (references, secrets);
    }

    private static bool IsAddOn(JsonElement definition, string field)
        => definition.TryGetProperty("references", out var references) && references.TryGetProperty(field, out var target)
            && target.TryGetProperty("module", out var module) && target.TryGetProperty("entity", out var entity) && AddOnReference.Known.ContainsKey(module.GetString() + "." + entity.GetString());

    /// <summary>The parameters of a positional record, or null when the text does not declare it.</summary>
    internal static IReadOnlyList<(string Type, string Name)>? RecordParameters(string code, string record)
    {
        var declaration = Pattern($@"\brecord\s+{record}\s*\(").Match(code);
        if (!declaration.Success)
        {
            return null;
        }

        var result = new List<(string, string)>();
        var depth = 0;
        var from = declaration.Index + declaration.Length;
        for (var i = from; i < code.Length; i++)
        {
            var c = code[i];
            if (c is '(' or '<' or '[')
            {
                depth++;
            }
            else if (depth > 0 && c is ')' or '>' or ']')
            {
                depth--;
            }
            else if (c == ',' || c == ')')
            {
                var parameter = Pattern(@"(?<type>[\w.]+(<[^>]*>)?\??(\[\])?)\s+(?<name>\w+)\s*(=.*)?$").Match(code[from..i].Trim());
                if (parameter.Success)
                {
                    result.Add((parameter.Groups["type"].Value, parameter.Groups["name"].Value));
                }

                from = i + 1;
                if (c == ')')
                {
                    return result;
                }
            }
        }

        return null;
    }

    private static FieldType TypeOf(string clr) => clr switch
    {
        "string" => FieldType.String,
        "int" => FieldType.Int,
        "long" => FieldType.Long,
        "decimal" => FieldType.Decimal,
        "bool" => FieldType.Bool,
        "DateOnly" => FieldType.Date,
        "DateTimeOffset" => FieldType.DateTime,
        "JsonField" => FieldType.Json,
        _ => FieldType.Guid,
    };

    // A property of the create request as the generated tests need it: the type, the longest text, the codes of a field of fixed values and the digits of a decimal.
    private static EntityField Field(string clr, string name, bool secret, string rules, string infrastructure)
    {
        var type = secret ? FieldType.Secret : TypeOf(clr.TrimEnd('?'));
        var length = Pattern($@"\bint {name}Length = (?<n>\d+);").Match(rules);
        var values = Pattern($@"\b{name}Values = \[(?<list>[^\]]*)\]").Match(rules);
        var precision = Pattern($@"e\.{name}\)[^;\n]*\.HasPrecision\((?<p>\d+), (?<s>\d+)\)").Match(infrastructure);
        return new EntityField(
            name,
            type,
            !clr.EndsWith('?'),
            length.Success ? int.Parse(length.Groups["n"].Value, CultureInfo.InvariantCulture) : 100,
            precision.Success ? int.Parse(precision.Groups["p"].Value, CultureInfo.InvariantCulture) : 18,
            precision.Success ? int.Parse(precision.Groups["s"].Value, CultureInfo.InvariantCulture) : 4,
            Values: values.Success ? [.. Pattern("\"(?<v>[^\"]*)\"").Matches(values.Groups["list"].Value).Select(static m => m.Groups["v"].Value)] : null);
    }

    /// <summary>The key of the entity whose files are in <paramref name="infrastructure"/>, as the property, or null.</summary>
    internal static string? KeyProperty(string infrastructure)
        => UniqueIndex().Match(infrastructure) is { Success: true } index ? index.Groups["key"].Value : null;
}

using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Eolent.Cli;

/// <summary>
/// The edits <c>--lines-of</c> makes to the files of the record and of its module, each from the old text to the new. A file that has the edit is left alone. A line that is not there as <c>entity add</c> wrote
/// it is an <see cref="InvalidOperationException"/> that names what to do by hand.
/// </summary>
internal static class LineEdits
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(1);

    // Replaces a text that is there exactly once.
    private static string Once(string text, string old, string replacement, string byHand)
    {
        var at = text.IndexOf(old, StringComparison.Ordinal);
        return at >= 0 && text.IndexOf(old, at + old.Length, StringComparison.Ordinal) < 0
            ? string.Concat(text.AsSpan(0, at), replacement, text.AsSpan(at + old.Length))
            : throw new InvalidOperationException(byHand);
    }

    // The same, inside the method that begins with a signature (it ends at the first brace at the depth of the members).
    private static string Within(string text, string signature, string old, string replacement, string byHand)
    {
        var start = text.IndexOf(signature, StringComparison.Ordinal);
        var end = start < 0 ? -1 : text.IndexOf("\n    }\n", start, StringComparison.Ordinal);
        if (end < 0)
        {
            throw new InvalidOperationException(byHand);
        }

        return string.Concat(text.AsSpan(0, start), Once(text[start..end], old, replacement, byHand), text.AsSpan(end));
    }

    private static string WithUsing(string text, string name)
        => text.Contains("using " + name + ";", StringComparison.Ordinal) ? text : "using " + name + ";\n" + text;

    public static string Rules(string text, LinesShape s)
    {
        var property = $"    /// <summary>The lines: the whole set, in their order.</summary>\n    public IReadOnlyList<{s.Child}Input>? Lines {{ get; init; }}\n";
        if (text.Contains($"IReadOnlyList<{s.Child}Input>? Lines", StringComparison.Ordinal))
        {
            return text;
        }

        var byHand = $"the requests of {s.Parent} are not as eolent entity add writes them: give Create{s.Parent} and Update{s.Parent} the property `IReadOnlyList<{s.Child}Input>? Lines`";
        var create = Regex.Match(text, $@"^public sealed record Create{s.Parent}\(.*\)(?<end>;\n|\n\{{\n)", RegexOptions.Multiline | RegexOptions.CultureInvariant, Limit);
        if (!create.Success)
        {
            throw new InvalidOperationException(byHand);
        }

        var end = create.Groups["end"];
        text = end.Value == ";\n"
            ? string.Concat(text.AsSpan(0, end.Index), "\n{\n" + property + "}\n", text.AsSpan(end.Index + end.Length))
            : string.Concat(text.AsSpan(0, end.Index + end.Length), property + "\n", text.AsSpan(end.Index + end.Length));
        text = Once(text, $"public sealed class Update{s.Parent}\n{{\n", $"public sealed class Update{s.Parent}\n{{\n{property}\n", byHand);
        return WithUsing(text, "System.Collections.Generic");
    }

    public static string Service(string text, LinesShape s)
    {
        if (text.Contains("beforeSave?.Invoke(entity);", StringComparison.Ordinal))
        {
            return text;
        }

        var p = s.Parent;
        var byHand = $"{p}Service is not as eolent entity add writes it: give CreateAsync and UpdateAsync an `Action<{p}>? beforeSave` that is called before the commit";
        var create = $"public async Task<{p}> CreateAsync(Create{p} request, CancellationToken cancellationToken)";
        var modifier = "async ";
        var plain = $"public Task<{p}> CreateAsync(Create{p} request, CancellationToken cancellationToken)";
        if (text.Contains(plain, StringComparison.Ordinal))
        {
            // A service with a loading operation makes the record in AddAsync, which the create and the load share: a load saves no lines with it.
            // A second CreateAsync comes below: a reference by the name alone would be ambiguous (CS0419), and the build treats that as an error.
            text = text.Replace("<see cref=\"CreateAsync\"/>", $"<see cref=\"CreateAsync(Create{p}, CancellationToken)\"/>", StringComparison.Ordinal);
            create = plain;
            modifier = string.Empty;
            text = Within(text, create, "return AddAsync(request, null, cancellationToken);", "return AddAsync(request, null, beforeSave, cancellationToken);", byHand);
            text = Once(text, "(request, legacyId, mark), cancellationToken);", "(request, legacyId, mark), null, cancellationToken);", byHand);
            var add = $"private async Task<{p}> AddAsync(Create{p} request, (Load{p} Old, string LegacyId, Action<string, string?> Mark)? loaded, ";
            text = Within(text, add, "_store.Add(entity);\n", "_store.Add(entity);\n        beforeSave?.Invoke(entity);\n", byHand);
            text = Once(text, add, add + $"Action<{p}>? beforeSave, ", byHand);
        }
        else
        {
            text = Within(text, create, "_store.Add(entity);\n", "_store.Add(entity);\n        beforeSave?.Invoke(entity);\n", byHand);
        }

        text = Once(text, create,
            $"public Task<{p}> CreateAsync(Create{p} request, CancellationToken cancellationToken) => CreateAsync(request, null, cancellationToken);\n\n"
            + $"    /// <summary>Creates a {p}; <paramref name=\"beforeSave\"/> adds what is saved with it (its lines).</summary>\n"
            + $"    public {modifier}Task<{p}> CreateAsync(Create{p} request, Action<{p}>? beforeSave, CancellationToken cancellationToken)", byHand);
        var update = $"public async Task UpdateAsync({p} entity, Update{p} change, CancellationToken cancellationToken)";
        text = Within(text, update, "        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);", "        beforeSave?.Invoke(entity);\n        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);", byHand);
        return Once(text, update,
            $"public Task UpdateAsync({p} entity, Update{p} change, CancellationToken cancellationToken) => UpdateAsync(entity, change, null, cancellationToken);\n\n"
            + $"    /// <summary>The same, with what <paramref name=\"beforeSave\"/> changes saved with it (its lines).</summary>\n"
            + $"    public async Task UpdateAsync({p} entity, Update{p} change, Action<{p}>? beforeSave, CancellationToken cancellationToken)", byHand);
    }

    public static string Endpoints(string text, LinesShape s)
    {
        if (text.Contains("MapLineOperations(endpoints);", StringComparison.Ordinal))
        {
            return text;
        }

        var p = s.Parent;
        var id = s.ParentRoute.IdParam;
        var lines = s.Service;
        var byHand = $"{p}Endpoints is not as eolent entity add writes it (a create, read or change handler or its mapping differs): answer the {p} with its lines there by hand, as {p}Lines.cs shows, or undo the change and run again";
        text = Once(text, $"public static class {p}Endpoints\n", $"public static partial class {p}Endpoints\n", byHand);
        if (s.Total is { } total)
        {
            text = text.Replace("string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt", $"decimal {total.Name}, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt", StringComparison.Ordinal)
                .Replace("entity.Version, entity.CreatedAt, entity.UpdatedAt", $"entity.{total.Name}, entity.Version, entity.CreatedAt, entity.UpdatedAt", StringComparison.Ordinal);
        }

        var response = Regex.Match(text, $@"^public sealed record {p}Response\((?<fields>.*)\)(?<end>;)$", RegexOptions.Multiline | RegexOptions.CultureInvariant, Limit);
        if (!response.Success)
        {
            throw new InvalidOperationException(byHand);
        }

        var fields = response.Groups["fields"].Value;
        var semicolon = response.Groups["end"].Index;
        text = string.Concat(text.AsSpan(0, semicolon),
            $"\n{{\n    /// <summary>The lines, in their order.</summary>\n    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]\n    public IReadOnlyList<{s.Child}Response>? Lines {{ get; init; }}\n}}",
            text.AsSpan(semicolon + 1));

        // The items of a list have no lines, in the answer and in the description (spec/lines.md section 2): a list answers a record of its own, as it does already for a record with long text.
        if (!text.Contains($"public sealed record {p}ListItem(", StringComparison.Ordinal))
        {
            var envelope = "/// <summary>The envelope of a list";
            text = Once(text, envelope, $"/// <summary>An item of a list of {p}: without the lines, which the read of one {p} carries (spec/lines.md section 2).</summary>\npublic sealed record {p}ListItem({fields});\n\n{envelope}", byHand);
            text = Once(text, $"public sealed record {p}ListResponse(IReadOnlyList<{p}Response> Items", $"public sealed record {p}ListResponse(IReadOnlyList<{p}ListItem> Items", byHand);
            var show = Regex.Match(text, $@"^    (private|internal) static {p}Response Show\({p} entity\) => new(?<args>\(.*\));\n", RegexOptions.Multiline | RegexOptions.CultureInvariant, Limit);
            if (!show.Success || !text.Contains(".Select(Show)", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(byHand);
            }

            text = text.Insert(show.Index + show.Length, $"\n    private static {p}ListItem Item({p} entity) => new{show.Groups["args"].Value};\n")
                .Replace(".Select(Show)", ".Select(Item)", StringComparison.Ordinal);
        }

        var one = $"(Func<string, HttpContext, {p}Service, Task<IResult>>)";
        text = Once(text, $"(Func<HttpContext, {p}Service, Task<IResult>>)CreateAsync)", $"(Func<HttpContext, {lines}, LineLimit, Task<IResult>>)CreateAsync)", byHand);
        text = Once(text, one + "GetAsync)", $"(Func<string, HttpContext, {p}Service, {lines}, Task<IResult>>)GetAsync)", byHand);
        text = Once(text, one + "UpdateAsync)", $"(Func<string, HttpContext, {p}Service, {lines}, LineLimit, Task<IResult>>)UpdateAsync)", byHand);
        text = Once(text, "        return endpoints;\n", "        MapLineOperations(endpoints);\n        return endpoints;\n", byHand);

        var createHandler = $"private static async Task<IResult> CreateAsync(HttpContext context, {p}Service service)";
        text = Within(text, createHandler,
            $"var request = await context.Request.ReadJsonBodyAsync<Create{p}>(context.RequestAborted).ConfigureAwait(false);\n        var entity = await service.CreateAsync(request, context.RequestAborted).ConfigureAwait(false);",
            "var (entity, stored) = await CreateWithLinesAsync(context, lines, limit).ConfigureAwait(false);", byHand);
        text = Within(text, createHandler, "Show(entity));", "Document(entity, stored));", byHand);
        text = Once(text, createHandler, $"private static async Task<IResult> CreateAsync(HttpContext context, {lines} lines, LineLimit limit)", byHand);

        var getHandler = $"private static async Task<IResult> GetAsync(string {id}, HttpContext context, {p}Service service)";
        text = Within(text, getHandler, "return Results.Ok(Show(entity));", "return Results.Ok(Document(entity, await lines.OfAsync(entity.Id, context.RequestAborted).ConfigureAwait(false)));", byHand);
        text = Once(text, getHandler, $"private static async Task<IResult> GetAsync(string {id}, HttpContext context, {p}Service service, {lines} lines)", byHand);

        var updateHandler = $"private static async Task<IResult> UpdateAsync(string {id}, HttpContext context, {p}Service service)";
        var malformed = "throw new EolentValidationException([new ValidationItem(\"Eolent.Validation.Malformed\")]);\n        }\n";
        text = Within(text, updateHandler, malformed,
            malformed + $"\n        // Everything that is wrong with the change and its lines is named in one answer.\n        var errors = new List<ValidationItem>();\n        patch = Readable<Update{p}>(context.Request, patch, errors);\n", byHand);
        text = Within(text, updateHandler, "await service.UpdateAsync(entity, change, context.RequestAborted).ConfigureAwait(false);",
            $"var sent = context.Request.ReadLines<{s.Child}Input>(patch, limit, nullIsNone: false, errors);\n        var stored = await lines.UpdateAsync(entity, change, sent, errors, context.RequestAborted).ConfigureAwait(false);", byHand);
        text = Within(text, updateHandler, "return Results.Ok(Show(entity));", "return Results.Ok(Document(entity, stored));", byHand);
        text = Once(text, updateHandler, $"private static async Task<IResult> UpdateAsync(string {id}, HttpContext context, {p}Service service, {lines} lines, LineLimit limit)", byHand);

        // A restore answers the record, so it carries the lines too.
        if (text.Contains("MapSoftDeleteActions", StringComparison.Ordinal))
        {
            var restore = Regex.Match(text, @"Restore = static async \(context, id\) => Show\((?<call>await .*)\),\n", RegexOptions.CultureInvariant, Limit);
            if (!restore.Success)
            {
                throw new InvalidOperationException(byHand);
            }

            text = string.Concat(text.AsSpan(0, restore.Index),
                "Restore = static async (context, id) =>\n            {\n"
                + $"                var entity = {restore.Groups["call"].Value};\n"
                + "                return await DocumentAsync(context, entity).ConfigureAwait(false);\n"
                + "            },\n",
                text.AsSpan(restore.Index + restore.Length));
        }

        text = WithUsing(text, "Eolent.Kernel.Lines");
        return WithUsing(text, "System.Collections.Generic");
    }

    // What an action that answers the record returns, without and with the lines.
    public static string ShownAnswer(string entity) => $"return Results.Ok({entity}Endpoints.Show(entity));";

    public static string DocumentAnswer(string entity) => $"return Results.Ok(await {entity}Endpoints.DocumentAsync(context, entity).ConfigureAwait(false));";

    public static string Domain(string text, LinesShape s)
    {
        var total = s.Total!.Name;
        return text.Contains($"public decimal {total} {{", StringComparison.Ordinal)
            ? text
            : Once(text, "    /// <summary>When the row was created.</summary>\n",
                $"    /// <summary>Computed by the server from the lines when they are saved (<see cref=\"{s.Totals}\"/>).</summary>\n    public decimal {total} {{ get; set; }}\n\n    /// <summary>When the row was created.</summary>\n",
                $"{s.Parent}.cs is not as eolent entity add writes it: give {s.Parent} the property `decimal {total}`");
    }

    public static string Model(string text, LinesShape s)
    {
        var column = $"entity.Property(static e => e.{s.Total!.Name}).HasPrecision(19, 4);\n";
        const string Id = "entity.Property(static e => e.Id).ValueGeneratedNever();\n";
        return text.Contains(column, StringComparison.Ordinal)
            ? text
            : Once(text, Id, Id + "            " + column, $"the model of {s.Parent} is not as eolent entity add writes it: give the column {s.Total.Name} the precision 19, 4");
    }

    public static string Tests(string text, LinesShape s)
        => text.Contains($"public sealed partial class {s.Parent}ApiTests", StringComparison.Ordinal)
            ? text
            : Once(text, $"public sealed class {s.Parent}ApiTests", $"public sealed partial class {s.Parent}ApiTests", $"{s.Parent}ApiTests is not as eolent entity add writes it: make the class partial");

    public static string Registration(string code, LinesShape s)
    {
        var loading = $"services.TryAddScoped<{s.Child}Service>();";
        if (code.Contains($"IModuleModel, {s.Child}Model>", StringComparison.Ordinal))
        {
            // Lines that were generated before they had a loading operation get its registration.
            var lines = $"services.TryAddScoped<{s.Service}>();";
            return code.Contains(loading, StringComparison.Ordinal) ? code : Once(code, lines, lines + "\n        " + loading, $"register {s.Child}Service by hand: {loading}");
        }

        var end = code.LastIndexOf("\n    }\n", StringComparison.Ordinal);
        if (end < 0 || !code.Contains("ConfigureServices(IServiceCollection services)", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"this does not look like the module class of the template; register {s.Child}Model, I{s.Child}Store and {s.Service} by hand.");
        }

        return code.Insert(end, $"\n\n        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, {s.Child}Model>());\n        services.TryAddScoped<I{s.Child}Store, Ef{s.Child}Store>();\n        services.TryAddScoped<{s.Service}>();\n        {loading}");
    }

    public static string Manifest(string json, LinesShape s)
    {
        if (JsonNode.Parse(json) is not JsonObject manifest)
        {
            throw new InvalidOperationException("module.json is not a JSON object.");
        }

        var entities = manifest["entities"] as JsonArray ?? [];
        manifest["entities"] ??= entities;
        if (entities.Any(e => e?["name"]?.GetValue<string>() == s.Child))
        {
            return json;
        }

        entities.Add(new JsonObject { ["name"] = s.Child, ["tenancy"] = "tenantScoped", ["linesOf"] = s.Module + "." + s.Parent, ["auditing"] = true });
        var text = manifest.ToJsonString(ModuleWiring.ManifestJson);
        return json.EndsWith('\n') ? text + "\n" : text;
    }
}

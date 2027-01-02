using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Eolent.Cli;

public sealed partial class CliApp
{
    [GeneratedRegex("^[A-Za-z][A-Za-z0-9]*(-[A-Za-z0-9]+)*$")]
    private static partial Regex Verb();

    private static readonly string[] ReservedVerbs = ["Read", "Create", "Update", "Delete"];

    /// <summary>
    /// <c>eolent action add &lt;Module&gt; &lt;Entity&gt; &lt;verb&gt;</c>: an action on one row of an entity (hub plan client-of-an-outside-service, decision 2), <c>POST /api/v1/&lt;plural&gt;/{id}/actions/&lt;verb&gt;</c>, with
    /// its request and answer, the permission <c>&lt;Module&gt;.&lt;Plural&gt;.&lt;Verb&gt;</c> after the entity's own, the use case to fill in, its registration and mapping, and a test with and without the permission.
    /// The manifest operation is written by the module's manifest test, which the command runs, as <c>entity add</c> does.
    /// </summary>
    private static async Task<string?> ActionAddAsync(Session session, Args args)
    {
        var problem = Check(args, ["request", "response", "prefix", "collection", "ui", "web"], 5);
        if (problem is not null)
        {
            return problem;
        }

        var module = args.Positional[2];
        var entity = args.Positional[3];
        var verbText = args.Positional[4];
        if (!PascalName().IsMatch(module) || !PascalName().IsMatch(entity))
        {
            return "give the module and the entity as one word each, starting with a capital letter (letters and digits only)";
        }

        if (!Verb().IsMatch(verbText))
        {
            return "give the verb as one word or words joined by hyphens, letters and digits (for example confirm, refresh-availability or RefreshAvailability)";
        }

        var verb = string.Concat(verbText.Split('-').Select(static w => char.ToUpperInvariant(w[0]) + w[1..]));
        if (ReservedVerbs.Contains(verb, StringComparer.Ordinal))
        {
            return $"{verb} is the name of an entity's own permission; give the action a verb of its own (for example Confirm)";
        }

        var route = Kebab(verb);
        var collection = args.Flag("collection");
        var response = args.Get("response") ?? "entity";
        if (collection && response == "entity")
        {
            return args.Get("response") is null
                ? "--collection needs --response <Record>: an action on the whole collection answers a record of its own (for example SyncResult), never the list"
                : "--response entity is refused for a collection action: there is no one row to answer with; give the name of a record of its own (for example SyncResult)";
        }

        if (response != "entity" && !PascalName().IsMatch(response))
        {
            return "--response is entity (the default: the entity as it is after the action) or the name of a record of its own, one word starting with a capital letter (for example RefreshResult)";
        }

        var request = new List<EntityField>();
        if (args.Get("request") is { } requestText)
        {
            foreach (var item in requestText.Split(',', StringSplitOptions.TrimEntries))
            {
                var (field, fieldProblem) = EntityDefinition.ParseField(item);
                if (field is null)
                {
                    return "--request " + fieldProblem;
                }

                if (field.IsSecret || field.IsJson || field.Reference is not null || field.Values is not null || field.Server || field.Group is not null)
                {
                    return $"--request: the field {field.Name} of the request takes required, a length or precision=P,S only (no secret, json, ref=, values=, group= or server)";
                }

                if (request.Any(f => string.Equals(f.Name, field.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    return $"--request: the field {field.Name} is given twice";
                }

                request.Add(field);
            }
        }

        var root = HostWiring.FindRoot(session.WorkingDirectory);
        if (root is null)
        {
            return "no solution file found here or above; run the command inside an application (eolent new)";
        }

        var (moduleFolder, prefix, _, moduleProblem) = FindModule(root, session.WorkingDirectory, module, args.Get("prefix"));
        if (moduleProblem is not null)
        {
            return moduleProblem;
        }

        // --ui: the button of a collection action on the entity's list screen, added by @eolent/web (decision 3 of the collection-actions plan).
        string? web = null;
        string? definitionPath = null;
        if (args.Flag("ui"))
        {
            if (UiProblem(args, root, session.WorkingDirectory, moduleFolder, entity, collection, request, out web, out definitionPath) is { } uiProblem)
            {
                return uiProblem;
            }

            // Node.js is checked before anything is written, as entity add --ui does.
            if (!session.DryRun && await WebTool.NodeProblemAsync(session, root).ConfigureAwait(false) is { } nodeProblem)
            {
                return nodeProblem;
            }
        }

        var ns = prefix + "." + module;
        var api = Path.Combine(moduleFolder, ns + ".Api");
        var application = Path.Combine(moduleFolder, ns + ".Application");
        var moduleClass = Path.Combine(api, module + "Module.cs");
        var moduleEndpoints = Path.Combine(api, module + "Endpoints.cs");
        var manifest = Path.Combine(api, "module.json");
        var entityEndpoints = Path.Combine(api, entity + "Endpoints.cs");
        var missing = new[] { moduleClass, moduleEndpoints, manifest }.FirstOrDefault(static p => !File.Exists(p));
        if (missing is not null)
        {
            session.Fail($"{missing} does not exist: this does not look like a module made from the eolent-module template.");
            return null;
        }

        if (!File.Exists(entityEndpoints) || !File.Exists(Path.Combine(application, entity + "Service.cs")))
        {
            return $"the module {module} has no entity {entity} (no {entity}Endpoints.cs and {entity}Service.cs): add it first with eolent entity add {entity} --module {module}";
        }

        var endpointsText = File.ReadAllText(entityEndpoints);
        var plural = CliApp.ReadPermission(module, endpointsText).Groups["plural"].Value;
        var show = $"static {entity}Response Show({entity} entity)";
        if (plural.Length == 0 || !endpointsText.Contains(show, StringComparison.Ordinal))
        {
            session.Fail($"{entityEndpoints} does not look like the endpoints of an entity made by eolent entity add (its Read permission and its Show method): write the action by hand.");
            return null;
        }

        var action = new ActionRequest(prefix, module, entity, plural, ApiRoute.Read(endpointsText, entity, plural), verb, route, request, response == "entity" ? null : response, collection, EntityDefinition.NumberAssignment(EntityDefinition.NumberPropertyOf(moduleFolder, ns, entity)))
        {
            Lines = File.Exists(Path.Combine(api, entity + "Lines.cs")),
        };
        var existing = Path.Combine(application, action.ClassName + ".cs");
        if (File.Exists(existing))
        {
            // One verb is a row action or a collection action of an entity, never both: the class and the operationId would be the same.
            var isCollection = !File.ReadAllText(existing).Contains($"RunAsync({entity} entity", StringComparison.Ordinal);
            if (isCollection != collection)
            {
                return $"{verb} is already a {(isCollection ? "collection" : "row")} action of {entity} ({action.ClassName}.cs); one verb is a row action or a collection action of an entity, never both: give this one a verb of its own";
            }
        }

        var files = new (string Path, string Text)[]
        {
            (Path.Combine(application, action.ClassName + ".cs"), ActionCode(action)),
            (Path.Combine(api, action.ClassName[..^"Action".Length] + "Endpoints.cs"), ActionEndpointsCode(action)),
            (Path.Combine(root, "tests", ns + ".Tests", action.ClassName + "Tests.cs"), ActionTestCode(action)),
        };

        // The files are the author's once they exist: a repeat keeps them as they are.
        for (var i = 0; i < files.Length; i++)
        {
            var (path, text) = files[i];
            if (i == files.Length - 1 && !Directory.Exists(Path.GetDirectoryName(path)))
            {
                session.Skip("create", path, "the module has no test project: no test was written");
            }
            else if (File.Exists(path))
            {
                session.Skip("create", path, "the file exists and is kept as it is");
            }
            else
            {
                session.WriteFile(path, text);
            }
        }

        if (action.Record is null && !collection)
        {
            session.Edit(entityEndpoints, "the answer of " + entity + " for its actions", code => code.Replace("private " + show, "internal " + show, StringComparison.Ordinal));
        }

        session.Edit(moduleClass, "register " + action.ClassName, code => AddActionRegistration(code, ns, action.ClassName));
        session.Edit(moduleEndpoints, "map the action " + route + " of " + entity, code => ModuleWiring.AddEndpointCall(code, $"endpoints.Map{action.ClassName}();", module));
        session.Edit(manifest, "the permission " + action.Permission, json => AddActionPermission(json, action));
        if (session.Failed)
        {
            return null;
        }

        await RunModuleTestsAsync(session, root, ns).ConfigureAwait(false);
        if (!session.Failed && web is not null && definitionPath is not null
            && await WebTool.RunAsync(session, root, WebTool.ApplicationVersion(root), "collection-action", "--definition", definitionPath, "--verb", verb, "--route", route, "--body", request.Count > 0 ? "empty" : "none", "--web", web).ConfigureAwait(false))
        {
            session.Next.Add("eolent web sync   (the button is typed against the host's API description)");
            session.Next.Add("cd web && npm run typecheck && npm test");
        }

        if (!session.Failed)
        {
            session.Next.Add(collection
                ? $"write what the action does in {files[0].Path} ({action.ClassName}.RunAsync): go through the {plural} (call another service or an outside service through its interface), change them, commit once, and answer {response} with what it did; a refusal is an EolentException with a code of the manifest's errors"
                : $"write what the action does in {files[0].Path} ({action.ClassName}.RunAsync): change the {entity}, call another service through its interface, commit once; a refusal is an EolentException with a code of the manifest's errors");
            session.Next.Add(collection
                ? $"grant {action.Permission} to the roles that may {route} the {plural} (POST /api/v1/{action.Api.Segment}/actions/{route})"
                : $"grant {action.Permission} to the roles that may {route} a {entity} (POST /api/v1/{action.Api.Segment}/{{{action.Api.IdParam}}}/actions/{route})");
        }

        return null;
    }

    // What --ui needs before anything is written: a collection action whose request can be sent empty, the web project, a @eolent/web that has the command, and the entity's screens.
    private static string? UiProblem(Args args, string root, string workingDirectory, string moduleFolder, string entity, bool collection, List<EntityField> request, out string? web, out string? definitionPath)
    {
        web = null;
        definitionPath = null;
        if (!collection)
        {
            return "--ui is for an action on the whole collection (--collection): the screens have a button for it in the list's actions";
        }

        if (request.Any(static f => f.Required))
        {
            return $"--ui sends an empty request and {request.First(static f => f.Required).Wire} is required: leave out --ui and write the button by hand, or make the property optional";
        }

        web = WebProject(root, workingDirectory, args.Get("web"), out var webProblem);
        if (webProblem is not null)
        {
            return webProblem;
        }

        var version = WebTool.ApplicationVersion(root);
        if (WebTool.VersionProblem(version) is { } versionProblem)
        {
            return versionProblem;
        }

        if (WebTool.Environment("EOLENT_WEB_PACKAGE") is not { Length: > 0 } && WebTool.IsOlder(version, WebDefinition.FirstCollectionActionRelease))
        {
            return $"the button of a collection action needs @eolent/web {WebDefinition.FirstCollectionActionRelease} or later and this application has {version}: raise EolentVersion in Directory.Packages.props, or leave out --ui";
        }

        definitionPath = WebDefinition.PathOf(moduleFolder, entity);
        var page = Path.Combine(web!, "src", "modules", Kebab(Path.GetFileName(moduleFolder).Split('.')[^1]), Kebab(entity) + ".tsx");
        return File.Exists(page) && File.Exists(definitionPath)
            ? null
            : $"{entity} has no screens in the web project ({page}): write them first with eolent entity add {entity} --ui (or leave out --ui here)";
    }

    private sealed record ActionRequest(string Prefix, string Module, string Entity, string Plural, ApiRoute Api, string Verb, string Route, IReadOnlyList<EntityField> Request, string? Record, bool Collection = false, string NumberSample = "")
    {
        public string Ns => Prefix + "." + Module;

        public string ClassName => Entity + Verb + "Action";

        public string RequestName => Entity + Verb + "Request";

        public string Permission => Module + "." + Plural + "." + Verb;

        public string Answer => Record ?? Entity;

        public bool Lines { get; init; }
    }

    // RefreshAvailability gives refresh-availability.
    private static string Kebab(string pascal)
    {
        var text = new StringBuilder();
        for (var i = 0; i < pascal.Length; i++)
        {
            if (i > 0 && char.IsAsciiLetterUpper(pascal[i]) && !char.IsAsciiLetterUpper(pascal[i - 1]))
            {
                text.Append('-');
            }

            text.Append(char.ToLowerInvariant(pascal[i]));
        }

        return text.ToString();
    }

    private static string ActionCode(ActionRequest action)
    {
        if (action.Collection)
        {
            return CollectionActionCode(action);
        }

        var hasRequest = action.Request.Count > 0;
        var parameters = string.Join(", ", action.Request.Select(static f => $"{f.CreateType} {f.Name}"));
        var docs = string.Concat(action.Request.Select(static f => $"/// <param name=\"{f.Name}\">The {f.Wire}.</param>\n"));
        var rules = new StringBuilder();
        foreach (var f in action.Request)
        {
            if (f.Type == FieldType.String)
            {
                rules.Append(CultureInfo.InvariantCulture, $"        RuleFor(static r => r.{f.Name}){(f.Required ? ".NotEmpty()" : string.Empty)}.MaximumLength({f.Length.ToString(CultureInfo.InvariantCulture)});\n");
            }
            else if (f.Required)
            {
                rules.Append(CultureInfo.InvariantCulture, $"        RuleFor(static r => r.{f.Name}).NotNull();\n");
            }
        }

        var requestTypes = hasRequest
            ? $$"""

                /// <summary>What a client sends to {{action.Route}} a {{action.Entity}}.</summary>
                {{docs}}public sealed record {{action.RequestName}}({{parameters}});

                /// <summary>The rules of the request.</summary>
                public sealed class {{action.RequestName}}Validator : AbstractValidator<{{action.RequestName}}>
                {
                    /// <summary>Creates the validator.</summary>
                    public {{action.RequestName}}Validator()
                    {
                {{(rules.Length == 0 ? "        // No rule yet: add the rules of the request here.\n" : rules.ToString())}}    }
                }

                """
            : string.Empty;
        var record = action.Record is null
            ? string.Empty
            : $$"""

                /// <summary>What the action {{action.Route}} answers. Add the properties it answers with.</summary>
                /// <param name="Id">The {{action.Entity}} the action ran on.</param>
                public sealed record {{action.Record}}(Guid Id);

                """;
        var validate = hasRequest ? $"        ArgumentNullException.ThrowIfNull(request);\n        new {action.RequestName}Validator().Validate(request).ThrowIfInvalid();\n" : string.Empty;
        var answer = action.Record is null ? "entity" : $"new {action.Record}(entity.Id)";
        return $$"""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            {{(hasRequest ? "using Eolent.Kernel.Validation;\nusing FluentValidation;\n" : string.Empty)}}using Eolent.Kernel.Persistence;
            using {{action.Ns}}.Domain;

            namespace {{action.Ns}}.Application;
            {{requestTypes}}{{record}}
            /// <summary>
            /// The action {{action.Route}} of a {{action.Entity}} (<c>POST /api/v1/{{action.Api.Segment}}/{id}/actions/{{action.Route}}</c>, permission <c>{{action.Permission}}</c>). Write what it does in
            /// <see cref="RunAsync"/>: change the {{action.Entity}} (and call another module or an outside service through its interface), then commit once through the unit of work, so validation, events and the
            /// audit apply. A refusal is an <c>EolentException</c> with a code of the module's manifest (<c>errors</c>).
            /// </summary>
            public sealed class {{action.ClassName}}
            {
                private readonly IUnitOfWork _unit;

                /// <summary>Creates the action; ask here for what it needs.</summary>
                public {{action.ClassName}}(IUnitOfWork unit)
                {
                    ArgumentNullException.ThrowIfNull(unit);
                    _unit = unit;
                }

                /// <summary>Runs the action on a loaded {{action.Entity}} of the current tenant.</summary>
                public async Task<{{action.Answer}}> RunAsync({{action.Entity}} entity, {{(hasRequest ? action.RequestName + " request, " : string.Empty)}}CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(entity);
            {{validate}}
                    // The work of the action goes here. It changes nothing yet, so the commit saves nothing.
                    await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return {{answer}};
                }
            }

            """.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n\n\n", "\n\n", StringComparison.Ordinal);
    }

    private static string ActionEndpointsCode(ActionRequest action)
    {
        if (action.Collection)
        {
            return CollectionActionEndpointsCode(action);
        }

        var hasRequest = action.Request.Count > 0;
        var path = $"/api/v1/{action.Api.Segment}/{{{action.Api.IdParam}}}/actions/{action.Route}";
        var operationId = action.Module.ToLowerInvariant() + action.Plural + action.Verb;
        var produces = action.Record is null ? $"{action.Entity}Response" : action.Record;
        var read = hasRequest
            ? $"\n        // An empty body, null or a body that is not JSON is a Malformed validation error (JsonBody); one that is JSON but not valid is the validator's.\n        var request = await context.Request.ReadJsonBodyAsync<{action.RequestName}>(context.RequestAborted).ConfigureAwait(false);\n"
            : string.Empty;
        // A record with lines is answered with them (spec/lines.md section 2).
        var answer = action.Record is null
            ? "        context.Response.SetETag(entity);\n        " + (action.Lines ? LineEdits.DocumentAnswer(action.Entity) : LineEdits.ShownAnswer(action.Entity))
            : "        return Results.Ok(answer);";
        var run = action.Record is null
            ? $"        await action.RunAsync(entity, {(hasRequest ? "request, " : string.Empty)}context.RequestAborted).ConfigureAwait(false);\n"
            : $"        var answer = await action.RunAsync(entity, {(hasRequest ? "request, " : string.Empty)}context.RequestAborted).ConfigureAwait(false);\n";
        return $$"""
            using System;
            using System.Threading.Tasks;
            using Eolent.Kernel.AspNetCore;
            using Eolent.Kernel.Errors;
            using Eolent.Kernel.Manifests;
            using {{action.Ns}}.Application;
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Http;
            using Microsoft.AspNetCore.Routing;

            namespace {{action.Ns}}.Api;

            /// <summary>The action {{action.Route}} of a {{action.Entity}}, declared once with <c>EolentOperation</c> (the OpenAPI description and the manifest <c>operations</c> are generated from it).</summary>
            public static class {{action.Entity}}{{action.Verb}}Endpoints
            {
                private const string Module = {{action.Module}}Endpoints.Module;

                /// <summary>Maps <c>POST {{path}}</c>.</summary>
                public static IEndpointRouteBuilder Map{{action.ClassName}}(this IEndpointRouteBuilder endpoints)
                {
                    ArgumentNullException.ThrowIfNull(endpoints);
                    endpoints.MapPost("{{path}}", (Func<string, HttpContext, {{action.Entity}}Service, {{action.ClassName}}, Task<IResult>>)RunAsync)
                        .RequirePermission("{{action.Permission}}")
                        .EolentOperation(Module, "{{operationId}}", Tenancy.TenantScoped, "{{action.Entity}}", "{{EntityDefinition.Words(action.Verb)}} a {{action.Entity}}.")
            {{(hasRequest ? $"            .Accepts<{action.RequestName}>(\"application/json\")\n" : string.Empty)}}{{(action.Record is null ? "            .EmitsETag()\n" : string.Empty)}}            .Produces<{{produces}}>(StatusCodes.Status200OK);
                    return endpoints;
                }

                private static async Task<IResult> RunAsync(string {{action.Api.IdParam}}, HttpContext context, {{action.Entity}}Service service, {{action.ClassName}} action)
                {
                    var entity = await service.GetRequiredAsync(ParseId({{action.Api.IdParam}}), context.RequestAborted).ConfigureAwait(false);
            {{read}}{{run}}{{answer}}
                }

                // An id that is not a UUID names nothing, like an id of another tenant: the same 404.
                private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();
            }

            """.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static string ActionTestCode(ActionRequest action)
    {
        if (action.Collection)
        {
            return CollectionActionTestCode(action);
        }

        var hasRequest = action.Request.Count > 0;
        var host = action.Module + "ApiHost";
        var body = hasRequest
            ? $"{host}.Json(new Dictionary<string, object?> {{ {string.Join(", ", action.Request.Select(static f => $"[\"{f.Wire}\"] = {f.Sample}"))} }})"
            : $"{host}.Json(new Dictionary<string, object?>())";
        var path = $"$\"/api/v1/{action.Api.Segment}/{{id}}/actions/{action.Route}\"";
        var entityKey = action.Entity.ToLowerInvariant();
        return $$"""
            using System;
            using System.Collections.Generic;
            using System.Net;
            using System.Threading.Tasks;
            using {{action.Ns}}.Domain;

            namespace {{action.Ns}}.Tests;

            /// <summary>The action {{action.Route}} of a {{action.Entity}} over HTTP: a person who holds {{action.Permission}} runs it, a person without it is refused, and another tenant's row is not found.</summary>
            public sealed class {{action.ClassName}}Tests
            {
                // A {{action.Entity}} of the tenant, added through the data layer.
                private static async Task<Guid> AddAsync({{host}} host, Guid tenant)
                {
                    var id = Guid.CreateVersion7();
                    var now = DateTimeOffset.UtcNow;
                    await host.InTenantAsync(tenant, context => context.Set<{{action.Entity}}>().Add(new {{action.Entity}} { Id = id, {{action.NumberSample}}CreatedAt = now, UpdatedAt = now }));
                    return id;
                }

                [Fact]
                public async Task A_person_with_the_permission_runs_the_action_on_a_{{entityKey}}()
                {
                    await using var host = new {{host}}();
                    var id = await AddAsync(host, {{host}}.TenantA);
                    using var client = host.Client({{host}}.AdminA, {{host}}.TenantA);
                    using var response = await client.PostAsync(new Uri({{path}}, UriKind.Relative), {{body}});
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    Assert.Equal(id, (await {{host}}.ReadAsync(response)).GetProperty("id").GetGuid());
                }

                [Fact]
                public async Task A_person_without_the_permission_is_refused()
                {
                    await using var host = new {{host}}();
                    var id = await AddAsync(host, {{host}}.TenantA);
                    using var client = host.Client({{host}}.NoRoleA, {{host}}.TenantA);
                    using var response = await client.PostAsync(new Uri({{path}}, UriKind.Relative), {{body}});
                    Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                }

                [Fact]
                public async Task Another_tenant_does_not_find_the_{{entityKey}}()
                {
                    await using var host = new {{host}}();
                    var id = await AddAsync(host, {{host}}.TenantA);
                    using var client = host.Client({{host}}.AdminB, {{host}}.TenantB);
                    using var response = await client.PostAsync(new Uri({{path}}, UriKind.Relative), {{body}});
                    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                }
            }

            """.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    /// <summary>Adds <c>services.TryAddScoped&lt;TAction&gt;();</c> at the end of <c>ConfigureServices</c>, with the using of the module's Application layer.</summary>
    internal static string AddActionRegistration(string code, string ns, string className)
    {
        ArgumentNullException.ThrowIfNull(code);
        var call = $"services.TryAddScoped<{className}>();";
        if (code.Contains(call, StringComparison.Ordinal))
        {
            return code;
        }

        var signature = code.IndexOf("ConfigureServices(IServiceCollection services)", StringComparison.Ordinal);
        var end = signature < 0 ? -1 : code.IndexOf("\n    }\n", signature, StringComparison.Ordinal);
        if (end < 0 || !code.Contains("using Microsoft.Extensions.DependencyInjection.Extensions;", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"this does not look like the module class of the template; add {call} to ConfigureServices by hand.");
        }

        code = code.Insert(end, "\n        " + call);
        return HostWiring.AddUsing(code, ns + ".Application");
    }

    private static readonly JsonSerializerOptions ActionManifestJson = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Adds the action's permission after the last permission of its entity (<c>&lt;Module&gt;.&lt;Plural&gt;</c> and below); a permission of that name is left as it is.</summary>
    private static string AddActionPermission(string json, ActionRequest action)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("module.json is not JSON: " + exception.Message);
        }

        if (parsed is not JsonObject manifest)
        {
            throw new InvalidOperationException("module.json is not a JSON object.");
        }

        var permissions = manifest["permissions"] as JsonArray ?? [];
        manifest["permissions"] ??= permissions;
        if (permissions.Any(p => p?["name"]?.GetValue<string>() == action.Permission))
        {
            return json;
        }

        var group = action.Module + "." + action.Plural;
        var last = -1;
        for (var i = 0; i < permissions.Count; i++)
        {
            if (permissions[i]?["name"]?.GetValue<string>() is { } name && (name == group || name.StartsWith(group + ".", StringComparison.Ordinal)))
            {
                last = i;
            }
        }

        if (last < 0)
        {
            throw new InvalidOperationException($"module.json has no permissions of {action.Entity} ({group}); add {action.Permission} by hand, with the parent {group}.");
        }

        permissions.Insert(last + 1, new JsonObject { ["name"] = action.Permission, ["displayName"] = EntityDefinition.Words(action.Verb) + " " + action.Plural, ["parent"] = group });
        var text = manifest.ToJsonString(ActionManifestJson);
        return json.EndsWith('\n') ? text + "\n" : text;
    }
}

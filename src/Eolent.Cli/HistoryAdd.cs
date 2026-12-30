using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Eolent.Cli;

public sealed partial class CliApp
{
    private const string AuditPackage = "Eolent.Audit";

    /// <summary>Why a module inside the eolent-dotnet repository is refused.</summary>
    internal const string HistoryInRepository = "a module of the eolent-dotnet repository maps its history by hand (endpoints.MapRecordHistory(...)); the command is for the modules of an application";

    /// <summary>A property of an entity that holds the id of another record whose name a history can give.</summary>
    private sealed record HistoryLink(string Property, string Target, string Plural, string Name, bool Soft)
    {
        /// <summary>The lines entity whose entries hold the property, when it is not the record itself.</summary>
        public string? Entity { get; init; }
    }

    /// <summary>The entity that gets a history.</summary>
    private sealed record HistoryOwner(string Prefix, string Module, string Entity, string Plural, ApiRoute Route, bool Soft, bool PersonOwned, IReadOnlyList<HistoryLink> Links)
    {
        public string Ns => Prefix + "." + Module;

        public string ClassName => Entity + "HistoryEndpoints";

        public string MapMethod => "Map" + Entity + "History";

        public string Permission => $"{Module}.{Plural}.ReadHistory";

        public string Path => "/api/v1/" + Route.Segment;

        /// <summary>What a row of the tests sets besides its id, so that the unique index of a key is satisfied.</summary>
        public string RowKey { get; init; } = string.Empty;
    }

    /// <summary>
    /// <c>eolent history add &lt;Module&gt; &lt;Entity&gt;</c>: a history on every record of an entity that exists (hub spec/history.md): who changed it, when, and the old and new values, read from the audit log.
    /// It writes new files and adds the permission to the manifest. <c>entity add --history</c> does the same for a new entity.
    /// </summary>
    private static async Task<string?> HistoryAddAsync(Session session, Args args)
    {
        var problem = Check(args, ["prefix"], 4);
        if (problem is not null)
        {
            return problem;
        }

        var module = args.Positional[2];
        var entity = args.Positional[3];
        if (!PascalName().IsMatch(module) || !PascalName().IsMatch(entity))
        {
            return "give the module and the entity as one word each, starting with a capital letter (letters and digits only)";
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

        if (HistoryProblem(root) is { } unsupported)
        {
            return unsupported;
        }

        var ns = prefix + "." + module;
        var api = Path.Combine(moduleFolder, ns + ".Api");
        var missing = new[] { module + "Module.cs", module + "Endpoints.cs", "module.json", ns + ".Api.csproj" }.Select(f => Path.Combine(api, f)).FirstOrDefault(static p => !File.Exists(p));
        if (missing is not null)
        {
            session.Fail($"{missing} does not exist: this does not look like a module made from the eolent-module template.");
            return null;
        }

        var entityEndpoints = Path.Combine(api, entity + "Endpoints.cs");
        var domain = Path.Combine(moduleFolder, ns + ".Domain", entity + ".cs");
        if (!File.Exists(entityEndpoints) || !File.Exists(domain))
        {
            return $"the module {module} has no entity {entity} (no {entity}Endpoints.cs and {entity}.cs): add it first with eolent entity add {entity} --module {module}";
        }

        var text = File.ReadAllText(entityEndpoints);
        var plural = ReadPlural(text, module);
        if (plural.Length == 0)
        {
            session.Fail($"{entityEndpoints} does not look like the endpoints of an entity made by eolent entity add (its Read permission): map the history by hand with endpoints.MapRecordHistory(...).");
            return null;
        }

        if (HistoryManifestProblem(File.ReadAllText(Path.Combine(api, "module.json")), entity) is { } manifestProblem)
        {
            return manifestProblem;
        }

        var owner = HistoryOfFiles(session, moduleFolder, prefix, module, entity, plural);
        WriteApiTestSupport(session, root, moduleFolder, prefix, module, new EntityDefinition(entity, plural, []));
        AddHistory(session, root, moduleFolder, owner);
        if (session.Failed)
        {
            return null;
        }

        MarkHistory(session, root, moduleFolder, entity);
        await RunModuleTestsAsync(session, root, ns).ConfigureAwait(false);
        HistoryNext(session, owner);
        return null;
    }

    // An entity that exists, as its own files describe it.
    private static HistoryOwner HistoryOfFiles(Session session, string moduleFolder, string prefix, string module, string entity, string plural)
    {
        var ns = prefix + "." + module;
        var endpoints = File.ReadAllText(Path.Combine(moduleFolder, ns + ".Api", entity + "Endpoints.cs"));
        var code = File.ReadAllText(Path.Combine(moduleFolder, ns + ".Domain", entity + ".cs"));
        return new HistoryOwner(prefix, module, entity, plural, ApiRoute.Read(endpoints, entity, plural), code.Contains("ISoftDeletable", StringComparison.Ordinal), code.Contains("IOwnedByPerson", StringComparison.Ordinal), LinksOf(session, moduleFolder, ns, module, entity))
        {
            RowKey = RowKey(moduleFolder, ns, entity),
        };
    }

    /// <summary>
    /// Lines added to a record that has a history: their entries are in it already, and the names of the records they refer to are added to its file, when that file is as this command wrote it.
    /// </summary>
    private static void AddLinesToHistory(Session session, string moduleFolder, LinesShape shape, string? before)
    {
        var path = Path.Combine(moduleFolder, shape.Ns + ".Api", shape.Parent + "HistoryEndpoints.cs");
        if (before is null || !File.Exists(path))
        {
            return;
        }

        var owner = HistoryOfFiles(session, moduleFolder, shape.Prefix, shape.Module, shape.Parent, shape.ParentPlural);
        var links = shape.Line.Fields.Where(static f => f.Reference is not null)
            .Select(f => WebDefinition.Target(moduleFolder, f.Reference!) is { } target && Link(moduleFolder, shape.Ns, shape.Module, f.Wire, target.Entity, target.Display) is { } link ? link with { Entity = shape.Child } : null)
            .OfType<HistoryLink>().ToList();
        if (links.Count == 0)
        {
            return;
        }

        var after = HistoryEndpointsCode(owner with { Links = [.. owner.Links.Where(l => l.Entity != shape.Child), .. links] });
        if (!Session.Differs(path, after))
        {
            return;
        }

        if (Session.Differs(path, before))
        {
            session.Next.Add($"the history of {shape.Parent} gives the ids of the records its lines refer to without their names: add them to References in {path} with Entity = \"{shape.Child}\"");
            return;
        }

        session.ReplaceFile(path, after, "the names of the records that the lines of " + shape.Parent + " refer to, in its history");
    }

    // The history file of the record as this command writes it before its lines are added, or null when the record has no history.
    private static string? HistoryBeforeLines(Session session, string moduleFolder, LinesShape shape)
        => File.Exists(Path.Combine(moduleFolder, shape.Ns + ".Api", shape.Parent + "HistoryEndpoints.cs"))
            ? HistoryEndpointsCode(HistoryOfFiles(session, moduleFolder, shape.Prefix, shape.Module, shape.Parent, shape.ParentPlural))
            : null;

    /// <summary>What stops a history in this solution before anything is written, or null: a history is read from the audit log, so the host needs the audit module.</summary>
    internal static string? HistoryProblem(string root)
    {
        if (File.Exists(Path.Combine(root, "src", "Eolent.Kernel", "Eolent.Kernel.csproj")))
        {
            return HistoryInRepository;
        }

        var props = Path.Combine(root, "Directory.Packages.props");
        if (!File.Exists(props))
        {
            return $"{props} does not exist: the application does not use central package management, so {AuditPackage} would have no version. Add the reference with its version by hand.";
        }

        if (HostWiring.FindHostProject(root, out _) is { } host)
        {
            var program = Path.Combine(Path.GetDirectoryName(host)!, "Program.cs");
            if (File.Exists(program) && !File.ReadAllText(program).Contains("new AuditModule(", StringComparison.Ordinal))
            {
                return $"a history is read from the audit log, and the host does not have it: add the package {AuditPackage}, modules.AddModule(new AuditModule()), builder.Services.AddEolentAudit() and app.MapEolentAudit() to {program} first";
            }
        }

        return null;
    }

    private static string ReadPlural(string endpoints, string module)
        => Regex.Match(endpoints, "RequirePermission\\(\"" + Regex.Escape(module) + "\\.(?<plural>[A-Z][A-Za-z0-9]*)\\.Read\"\\)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)).Groups["plural"].Value;

    // spec/history.md section 1: an entity that is read by its id, audited and tenant data, and not lines.
    private static string? HistoryManifestProblem(string json, string entity)
    {
        JsonNode? manifest;
        try
        {
            manifest = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return "module.json is not JSON";
        }

        var declared = (manifest?["entities"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(e => e["name"]?.GetValue<string>() == entity);
        if (declared is null)
        {
            return $"module.json has no entity {entity}";
        }

        if (declared["linesOf"] is not null)
        {
            return $"{entity} is lines: its changes are in the history of its record";
        }

        if (declared["auditing"]?.GetValue<bool>() == false || declared["tenancy"]?.GetValue<string>() == "none")
        {
            return $"{entity} must be audited tenant data to have a history";
        }

        return null;
    }

    // The references of an entity that exists, from its definition for the web project and the files of the entities it refers to.
    private static List<HistoryLink> LinksOf(Session session, string moduleFolder, string ns, string module, string entity)
    {
        var links = new List<HistoryLink>();
        var path = WebDefinition.PathOf(moduleFolder, entity);
        if (!File.Exists(path))
        {
            session.Next.Add($"{entity} has no definition ({path}), so the history gives the ids of linked records without their names: add them to the RecordHistory of {entity}HistoryEndpoints.cs (References)");
            return links;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            AddLinks(document.RootElement, null);
            // The lines of the record: their entries are part of its history.
            if (document.RootElement.TryGetProperty("lines", out var lines))
            {
                AddLinks(lines, lines.GetProperty("entity").GetString());
            }

            void AddLinks(JsonElement block, string? lineEntity)
            {
                if (!block.TryGetProperty("references", out var references))
                {
                    return;
                }

                foreach (var reference in references.EnumerateObject())
                {
                    var target = reference.Value.GetProperty("entity").GetString()!;
                    var display = reference.Value.GetProperty("display").GetString()!;
                    if (Link(moduleFolder, ns, module, reference.Name, target, display) is { } link)
                    {
                        links.Add(link with { Entity = lineEntity });
                    }
                }
            }
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            session.Next.Add($"{path} could not be read, so the history gives the ids of linked records without their names");
        }

        return links;
    }

    // A name is given only from a text property of the linked record; the plural and soft delete are read from the target's own files.
    private static HistoryLink? Link(string moduleFolder, string ns, string module, string wire, string target, string display)
    {
        var endpoints = Path.Combine(moduleFolder, ns + ".Api", target + "Endpoints.cs");
        var domain = Path.Combine(moduleFolder, ns + ".Domain", target + ".cs");
        if (!File.Exists(endpoints) || !File.Exists(domain))
        {
            return null;
        }

        var name = char.ToUpperInvariant(display[0]) + display[1..];
        var code = File.ReadAllText(domain);
        var plural = ReadPlural(File.ReadAllText(endpoints), module);
        return plural.Length > 0 && Regex.IsMatch(code, $@"public (required )?string\?? {name} \{{", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))
            ? new HistoryLink(wire, target, plural, name, code.Contains("ISoftDeletable", StringComparison.Ordinal))
            : null;
    }

    /// <summary>The history of a new entity: what <c>history add</c> reads from the files, taken from the definition that <c>entity add</c> writes.</summary>
    private static HistoryOwner HistoryOfNew(string moduleFolder, string prefix, string module, EntityDefinition entity, IReadOnlyDictionary<string, ReferenceTarget> targets)
    {
        var ns = prefix + "." + module;
        var links = new List<HistoryLink>();
        foreach (var field in entity.Fields.Where(static f => f.Reference is not null))
        {
            if (targets.TryGetValue(field.Name, out var target) && Link(moduleFolder, ns, module, field.Wire, target.Entity, target.Display) is { } link)
            {
                links.Add(link);
            }
        }

        return new HistoryOwner(prefix, module, entity.Name, entity.Plural, entity.Route, entity.SoftDelete, entity.Owned == "person", links)
        {
            RowKey = entity.KeyField is { } key && !entity.Lookup ? $"{key.Name} = {EntityGenerator.DistinctValue(key.Type, key.Length)}, " : string.Empty,
        };
    }

    /// <summary>Writes the operation and its tests and wires them.</summary>
    private static void AddHistory(Session session, string root, string moduleFolder, HistoryOwner owner)
    {
        var api = Path.Combine(moduleFolder, owner.Ns + ".Api");
        var testFolder = Path.Combine(root, "tests", owner.Ns + ".Tests");
        var endpoints = Path.Combine(api, owner.ClassName + ".cs");
        if (File.Exists(endpoints) && !File.ReadAllText(endpoints).Contains("MapRecordHistory(", StringComparison.Ordinal))
        {
            session.Fail($"{endpoints} exists and is something else (an entity called {owner.Entity}History?): map the history of {owner.Entity} by hand with endpoints.MapRecordHistory(...).");
            return;
        }

        WriteOnce(session, endpoints, HistoryEndpointsCode(owner));
        session.Edit(Path.Combine(api, owner.Module + "Endpoints.cs"), "map the history of " + owner.Entity, code => ModuleWiring.AddEndpointCall(code, $"endpoints.{owner.MapMethod}();", owner.Module));
        var manifest = Path.Combine(api, "module.json");
        session.Edit(manifest, "history of " + owner.Entity + " and its permission", json => AddHistoryToManifest(json, owner.Module, owner.Entity, owner.Plural));
        session.Edit(manifest, "the dependency on the audit module", json => AddDependency(json, "audit", ">=" + WebTool.ApplicationVersion(root)));

        var tests = Path.Combine(testFolder, owner.Ns + ".Tests.csproj");
        if (File.Exists(tests))
        {
            WriteOnce(session, Path.Combine(testFolder, owner.Entity + "HistoryTests.cs"), HistoryTestCode(owner));
            session.Edit(tests, "reference " + AuditPackage, static xml => HostWiring.AddPackageReference(xml, AuditPackage));
            session.Edit(Path.Combine(root, "Directory.Packages.props"), "the version of " + AuditPackage, static xml => HostWiring.AddPackageVersion(xml, AuditPackage));
            EditOrPlan(session, Path.Combine(testFolder, owner.Module + "ApiHost.cs"), "the audit log in the tests", code => AddAuditToTestHost(code, owner.Module));
            EditOrPlan(session, Path.Combine(testFolder, "ManifestOperationsTests.cs"), "the audit module in the manifest test", code => AddAuditToManifestTest(code, owner.Module));
        }
        else
        {
            session.Skip("create", tests, "the module has no test project: no test was written");
        }
    }

    private static string AddHistoryToManifest(string json, string module, string entity, string plural)
    {
        var manifest = JsonNode.Parse(json) as JsonObject ?? throw new InvalidOperationException("module.json is not a JSON object.");
        var declared = (manifest["entities"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(e => e["name"]?.GetValue<string>() == entity)
            ?? throw new InvalidOperationException($"module.json has no entity {entity}");
        var permissions = manifest["permissions"] as JsonArray ?? throw new InvalidOperationException("module.json has no permissions");
        var name = $"{module}.{plural}.ReadHistory";
        var changed = false;
        if (!permissions.Any(p => p?["name"]?.GetValue<string>() == name))
        {
            permissions.Add(new JsonObject { ["name"] = name, ["displayName"] = "Read the history of " + plural, ["parent"] = $"{module}.{plural}" });
            changed = true;
        }

        if (declared["history"]?.GetValue<bool>() != true)
        {
            declared["history"] = true;
            changed = true;
        }

        return changed ? manifest.ToJsonString(DependencyJson) + "\n" : json;
    }

    /// <summary>Puts the audit log into the module's test host, unless it has it. The outbox delivers the entries to the log.</summary>
    internal static string AddAuditToTestHost(string code, string module)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (!code.Contains("new AuditModule(", StringComparison.Ordinal))
        {
            code = InsertBefore(code, $"AddModule(new {module}Module())", "AddModule(new AuditModule()).");
        }

        foreach (var call in new[] { "AddEolentAudit", "AddEolentOutbox" })
        {
            if (!code.Contains(call + "(", StringComparison.Ordinal))
            {
                code = InsertBefore(code, "builder.Services.AddEolentTestAuthentication(", $"builder.Services.{call}();\n        ");
            }
        }

        return HostWiring.AddUsing(code, "Eolent.Audit.Api");
    }

    /// <summary>Loads the audit module in the module's manifest test, because the manifest now depends on it.</summary>
    internal static string AddAuditToManifestTest(string code, string module)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (!code.Contains("new AuditModule(", StringComparison.Ordinal))
        {
            code = InsertBefore(code, $"AddModule(new {module}Module())", "AddModule(new AuditModule()).");
        }

        // The operations of a loaded module are in its manifest, so the check needs them mapped.
        if (!code.Contains("MapEolentAudit(", StringComparison.Ordinal))
        {
            code = InsertAfter(code, $"app.MapEolent{module}();\n", "        app.MapEolentAudit();\n");
        }

        return HostWiring.AddUsing(code, "Eolent.Audit.Api");
    }

    // The definition of the screens says "history": true. A release of @eolent/web before FirstHistoryWebVersion refuses a definition with a property it does not know, so an older application gets none.
    private static void MarkHistory(Session session, string root, string moduleFolder, string entity)
    {
        var path = WebDefinition.PathOf(moduleFolder, entity);
        if (!File.Exists(path) || WebDefinition.HasHistory(path))
        {
            return;
        }

        if (WebTool.HistoryProblem(WebTool.ApplicationVersion(root)) is { } older)
        {
            session.Next.Add(older);
            return;
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(File.ReadAllText(path));
        }
        catch (JsonException)
        {
            session.Next.Add($"{path} is not valid JSON, so it was not marked: fix it and add \"history\": true by hand");
            return;
        }

        if (parsed is not JsonObject definition || !(definition["definitionVersion"] is JsonValue number && number.TryGetValue<int>(out var version) && version >= 2))
        {
            session.Next.Add($"the web definition of {entity} is of version 1, which cannot show a history");
            return;
        }

        definition["history"] = true;
        session.ReplaceFile(path, definition.ToJsonString(DependencyJson) + "\n", "the definition of " + entity + " for the web project: history");
        session.Next.Add($"the history of {entity} in the web project: a page that was written before gets it by hand, or delete the page and run eolent web sync and the screens command again");
    }

    private static void HistoryNext(Session session, HistoryOwner owner)
    {
        session.Next.Add($"give {owner.Permission} to the people who may see who changed a {owner.Entity} and the earlier values; they need {owner.Module}.{owner.Plural}.Read too (GET {owner.Path}/{{{owner.Route.IdParam}}}/history)");
        session.Next.Add("the history goes back as far as the audit log is kept (Eolent:Audit retention); say so to its readers");
        session.Next.Add("the audit log has two new columns for the lines of a record (parent type and id): an application that ran the audit module before needs a migration once (eolent migrations add AuditParent)");
    }

    private static string HistoryEndpointsCode(HistoryOwner owner)
    {
        var references = new StringBuilder();
        if (owner.Links.Count > 0)
        {
            references.Append("\n            References =\n            [\n");
            foreach (var link in owner.Links)
            {
                var of = link.Entity is null ? string.Empty : $"\n                    Entity = \"{link.Entity}\",";
                var restore = link.Soft ? $"\n                    RestorePermission = \"{owner.Module}.{link.Plural}.Restore\"," : string.Empty;
                references.Append(System.Globalization.CultureInfo.InvariantCulture, $$"""
                                    new HistoryReference
                                    {
                                        Property = "{{link.Property}}",{{of}}
                                        ReadPermission = "{{owner.Module}}.{{link.Plural}}.Read",{{restore}}
                                        Names = static (context, ids, deleted) => context.RequestServices.GetRequiredService<EolentDbContext>()
                                            .RecordNamesAsync<{{link.Target}}>(ids, static r => r.{{link.Name}}, deleted, context.RequestAborted),
                                    },

                    """);
            }

            references.Append("            ],");
        }

        var people = owner.PersonOwned ? "\n            People = [\"ownerUserId\"]," : string.Empty;
        return $$"""
            using Eolent.Kernel.AspNetCore;
            using Eolent.Kernel.Data;
            using {{owner.Ns}}.Domain;
            using Microsoft.AspNetCore.Routing;
            using Microsoft.Extensions.DependencyInjection;

            namespace {{owner.Ns}}.Api;

            /// <summary>Who changed a {{owner.Entity}} and when (hub spec/history.md): GET {{owner.Path}}/{id}/history.</summary>
            public static class {{owner.ClassName}}
            {
                /// <summary>Maps the history of {{owner.Entity}}.</summary>
                public static IEndpointRouteBuilder {{owner.MapMethod}}(this IEndpointRouteBuilder endpoints)
                    => endpoints.MapRecordHistory(new RecordHistory
                    {
                        Module = {{owner.Module}}Endpoints.Module,
                        Entity = "{{owner.Entity}}",
                        RecordPath = "{{owner.Path}}/{{{owner.Route.IdParam}}}",
                        OperationPrefix = "{{char.ToLowerInvariant(owner.Module[0])}}{{owner.Module[1..]}}{{owner.Plural}}",
                        HistoryPermission = "{{owner.Permission}}",
                        ReadPermission = "{{owner.Module}}.{{owner.Plural}}.Read",
                        Exists = static (context, id) => context.RequestServices.GetRequiredService<EolentDbContext>().HasRecordAsync<{{owner.Entity}}>(id, context.RequestAborted),{{references}}{{people}}
                    });
            }

            """;
    }

    private static string HistoryTestCode(HistoryOwner owner)
    {
        var host = owner.Module + "ApiHost";
        var soft = owner.Soft
            ? $$"""


                    [Fact]
                    public async Task A_deleted_{{owner.Entity.ToLowerInvariant()}}_has_no_history_until_it_is_restored_and_then_says_both()
                    {
                        await using var host = new {{host}}();
                        var id = await AddAsync(host);
                        using var client = host.Client({{host}}.AdminA, {{host}}.TenantA);
                        using (var request = new HttpRequestMessage(HttpMethod.Delete, new Uri($"{{owner.Path}}/{id}", UriKind.Relative)))
                        {
                            request.Headers.TryAddWithoutValidation("If-Match", "*");
                            using var deleted = await client.SendAsync(request);
                            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
                        }

                        using (var hidden = await client.GetAsync(History(id)))
                        {
                            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
                        }

                        using (var restored = await client.PostAsync(new Uri($"{{owner.Path}}/{id}/actions/restore", UriKind.Relative), null))
                        {
                            Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
                        }

                        // The log is written after the change.
                        var kinds = new List<string?>();
                        for (var i = 0; i < 100 && kinds.Count < 2; i++)
                        {
                            await Task.Delay(100);
                            using var response = await client.GetAsync(History(id));
                            kinds = [.. (await {{host}}.ReadAsync(response)).GetProperty("items").EnumerateArray().Select(static e => e.GetProperty("kind").GetString())];
                        }

                        Assert.Equal("restore,delete", string.Join(',', kinds));
                    }
                """
            : string.Empty;
        var usings = owner.Soft ? "using System.Collections.Generic;\nusing System.Linq;\nusing System.Net;\nusing System.Net.Http;" : "using System.Net;";
        return $$"""
            using System;
            {{usings}}
            using System.Threading.Tasks;
            using {{owner.Ns}}.Domain;

            namespace {{owner.Ns}}.Tests;

            /// <summary>The history of a {{owner.Entity}}: who may read it, and what is not there.</summary>
            public sealed class {{owner.Entity}}HistoryTests
            {
                private static Uri History(Guid id, string query = "") => new($"{{owner.Path}}/{id}/history{query}", UriKind.Relative);

                private static async Task<Guid> AddAsync({{host}} host)
                {
                    var id = Guid.CreateVersion7();
                    var now = DateTimeOffset.UtcNow;
                    await host.InTenantAsync({{host}}.TenantA, context => context.Set<{{owner.Entity}}>().Add(new {{owner.Entity}} { Id = id, {{owner.RowKey}}CreatedAt = now, UpdatedAt = now }));
                    return id;
                }

                [Fact]
                public async Task The_history_is_read_with_the_permission_by_the_records_own_tenant_only()
                {
                    await using var host = new {{host}}();
                    var id = await AddAsync(host);
                    using (var client = host.Client({{host}}.AdminA, {{host}}.TenantA))
                    {
                        using var response = await client.GetAsync(History(id));
                        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                        Assert.Equal(System.Text.Json.JsonValueKind.Null, (await {{host}}.ReadAsync(response)).GetProperty("nextCursor").ValueKind);
                        using var missing = await client.GetAsync(History(Guid.CreateVersion7()));
                        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
                        using var wrong = await client.GetAsync(History(id, "?sort=occurredAt"));
                        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
                    }

                    using (var other = host.Client({{host}}.AdminB, {{host}}.TenantB))
                    {
                        using var response = await other.GetAsync(History(id));
                        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                    }

                    using var nobody = host.Client({{host}}.NoRoleA, {{host}}.TenantA);
                    using var refused = await nobody.GetAsync(History(id));
                    Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
                }{{soft}}
            }

            """;
    }
}

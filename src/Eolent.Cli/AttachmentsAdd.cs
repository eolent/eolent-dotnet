using System;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Eolent.Cli;

public sealed partial class CliApp
{
    private const string FilesPackage = "Eolent.Files";

    /// <summary>Why an entity without its update is refused: the contract gives adding and removing a file the permission of the record's update (spec/files.md).</summary>
    internal const string AttachmentsNeedUpdate = "files need the entity's update operation: a person who may change the record may add and remove its files, and without it there is no such permission";

    /// <summary>Why a module inside the eolent-dotnet repository is refused.</summary>
    internal const string AttachmentsInRepository = "a module of the eolent-dotnet repository uses another module through its Contracts project only, so it cannot use the files module this way; the command is for the modules of an application";

    /// <summary>The entity that gets files.</summary>
    /// <param name="Prefix">The prefix of the module's projects.</param>
    /// <param name="Module">The module.</param>
    /// <param name="Entity">The entity.</param>
    /// <param name="Plural">Its plural.</param>
    /// <param name="Route">Where its list and record are.</param>
    /// <param name="Delete">Whether it has a delete operation.</param>
    /// <param name="Soft">Whether that delete keeps the row (restore and purge): the files then stay, hidden with the record, until a purge.</param>
    private sealed record FilesOwner(string Prefix, string Module, string Entity, string Plural, ApiRoute Route, bool Delete, bool Soft = false)
    {
        /// <summary>What a row of the files tests sets besides its id, so that rows of an entity with a key differ: <c>Code = ..., </c> or nothing.</summary>
        public string RowKey { get; init; } = string.Empty;

        public string Ns => Prefix + "." + Module;

        public string ClassName => Entity + "FilesEndpoints";

        public string MapMethod => "Map" + Entity + "Files";

        public string Key => Entity.ToLowerInvariant();

        public string Path => "/api/v1/" + Route.Segment + "/{" + Route.IdParam + "}";
    }

    /// <summary>
    /// <c>eolent attachments add &lt;Module&gt; &lt;Entity&gt;</c>: files on the records of an entity that exists (hub ADR 0029, spec/files.md). It writes new files only (the operations and their tests) and adds
    /// what the module and its test project need; the first entity of an application also wires the files module into the host. <c>entity add --attachments</c> does the same for a new entity.
    /// </summary>
    private static async Task<string?> AttachmentsAddAsync(Session session, Args args)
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

        if (AttachmentsProblem(root) is { } unsupported)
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
        if (!File.Exists(entityEndpoints) || !File.Exists(Path.Combine(moduleFolder, ns + ".Application", entity + "Service.cs")))
        {
            return $"the module {module} has no entity {entity} (no {entity}Endpoints.cs and {entity}Service.cs): add it first with eolent entity add {entity} --module {module}";
        }

        var text = File.ReadAllText(entityEndpoints);
        var plural = Regex.Match(text, "RequirePermission\\(\"" + Regex.Escape(module) + "\\.(?<plural>[A-Z][A-Za-z0-9]*)\\.Read\"\\)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)).Groups["plural"].Value;
        if (plural.Length == 0)
        {
            session.Fail($"{entityEndpoints} does not look like the endpoints of an entity made by eolent entity add (its Read permission): map the files by hand with endpoints.MapRecordFiles(...).");
            return null;
        }

        if (!text.Contains($"RequirePermission(\"{module}.{plural}.Update\")", StringComparison.Ordinal))
        {
            return $"{entity}: {AttachmentsNeedUpdate}";
        }

        var route = ApiRoute.Read(text, entity, plural);
        var owner = new FilesOwner(prefix, module, entity, plural, route, text.Contains($"MapDelete(\"/api/v1/{route.Segment}/{{", StringComparison.Ordinal), text.Contains("MapSoftDeleteActions(", StringComparison.Ordinal));
        WriteApiTestSupport(session, root, moduleFolder, prefix, module, new EntityDefinition(entity, plural, []));
        // A numbered entity's row gets a number of its own, unless the unique index read below is the number's and gives it one already.
        var number = EntityDefinition.NumberPropertyOf(moduleFolder, ns, entity);
        var rowKey = RowKey(moduleFolder, ns, entity);
        owner = owner with { RowKey = (number is null || rowKey.StartsWith(number + " = ", StringComparison.Ordinal) ? string.Empty : EntityDefinition.NumberAssignment(number)) + rowKey };
        var wired = AddAttachments(session, root, moduleFolder, owner);
        if (session.Failed)
        {
            AttachmentsMigration(session, wired);
            return null;
        }

        MarkDefinition(session, moduleFolder, owner);
        await RunModuleTestsAsync(session, root, ns).ConfigureAwait(false);

        // Also after a failed test run: the host is changed, and a repeat finds the files module in it and would not name the migration again.
        AttachmentsNext(session, root, owner, wired);

        return null;
    }

    // The key of an entity that exists, read from its unique index and its class; a lookup's code is a key too, but its rows are left as they are.
    private static string RowKey(string moduleFolder, string ns, string entity)
    {
        var store = Path.Combine(moduleFolder, ns + ".Infrastructure", entity + "Store.cs");
        var domain = Path.Combine(moduleFolder, ns + ".Domain", entity + ".cs");
        var rules = Path.Combine(moduleFolder, ns + ".Application", entity + "Rules.cs");
        var service = Path.Combine(moduleFolder, ns + ".Application", entity + "Service.cs");
        if (!File.Exists(store) || !File.Exists(domain) || (File.Exists(service) && File.ReadAllText(service).Contains("CodeTakenAsync(", StringComparison.Ordinal))
            || ImportShape.KeyProperty(File.ReadAllText(store)) is not { } key)
        {
            return string.Empty;
        }

        var type = Regex.Match(File.ReadAllText(domain), $@"public (?<type>string|int|long|Guid)\?? {key} \{{", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)).Groups["type"].Value;
        var length = File.Exists(rules) ? Regex.Match(File.ReadAllText(rules), $@"\bint {key}Length = (?<n>\d+);", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)) : Match.Empty;
        return type.Length == 0 ? string.Empty : $"{key} = {EntityGenerator.DistinctValue(type == "string" ? FieldType.String : type == "Guid" ? FieldType.Guid : FieldType.Int, length.Success ? int.Parse(length.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture) : 100)}, ";
    }

    /// <summary>What stops files in this solution before anything is written, or null.</summary>
    internal static string? AttachmentsProblem(string root)
    {
        if (File.Exists(Path.Combine(root, "src", "Eolent.Kernel", "Eolent.Kernel.csproj")))
        {
            return AttachmentsInRepository;
        }

        var props = Path.Combine(root, "Directory.Packages.props");
        return File.Exists(props) ? null : $"{props} does not exist: the application does not use central package management, so {FilesPackage} would have no version. Add the reference with its version by hand.";
    }

    /// <summary>Writes the operations and their tests and wires them; true when this run put the files module into the host (so a migration follows).</summary>
    private static bool AddAttachments(Session session, string root, string moduleFolder, FilesOwner owner)
    {
        var api = Path.Combine(moduleFolder, owner.Ns + ".Api");
        var testFolder = Path.Combine(root, "tests", owner.Ns + ".Tests");
        var endpoints = Path.Combine(api, owner.ClassName + ".cs");
        if (File.Exists(endpoints) && !File.ReadAllText(endpoints).Contains("MapRecordFiles(", StringComparison.Ordinal))
        {
            session.Fail($"{endpoints} exists and is something else (an entity called {owner.Entity}Files?): map the files of {owner.Entity} by hand with endpoints.MapRecordFiles(...).");
            return false;
        }

        WriteOnce(session, endpoints, FilesEndpointsCode(owner));
        session.Edit(Path.Combine(api, owner.Ns + ".Api.csproj"), "reference " + FilesPackage, static xml => HostWiring.AddPackageReference(xml, FilesPackage));
        session.Edit(Path.Combine(root, "Directory.Packages.props"), "the version of " + FilesPackage, static xml => HostWiring.AddPackageVersion(xml, FilesPackage));
        session.Edit(Path.Combine(api, owner.Module + "Module.cs"), "the files of a " + owner.Entity + " go with it", code => AddFilesRegistration(code, owner));
        session.Edit(Path.Combine(api, owner.Module + "Endpoints.cs"), "map the files of " + owner.Entity, code => ModuleWiring.AddEndpointCall(code, $"endpoints.{owner.MapMethod}();", owner.Module));
        session.Edit(Path.Combine(api, "module.json"), "the dependency on the files module", json => AddDependency(json, "files", ">=" + WebTool.ApplicationVersion(root)));

        var tests = Path.Combine(testFolder, owner.Ns + ".Tests.csproj");
        if (File.Exists(tests))
        {
            WriteOnce(session, Path.Combine(testFolder, owner.Entity + "FilesTests.cs"), FilesTestCode(owner));
            session.Edit(tests, "reference Eolent.Audit", static xml => HostWiring.AddPackageReference(xml, "Eolent.Audit"));
            session.Edit(Path.Combine(root, "Directory.Packages.props"), "the version of Eolent.Audit", static xml => HostWiring.AddPackageVersion(xml, "Eolent.Audit"));
            EditOrPlan(session, Path.Combine(testFolder, owner.Module + "ApiHost.cs"), "the files module in the tests", code => AddFilesToTestHost(code, owner.Module));
            EditOrPlan(session, Path.Combine(testFolder, "ManifestOperationsTests.cs"), "the files module in the manifest test", code => AddFilesToManifestTest(code, owner.Module));
        }
        else
        {
            session.Skip("create", tests, "the module has no test project: no test was written");
        }

        return !session.Failed && WireFilesIntoHost(session, root);
    }

    // In a dry run a file that this command would write first is not there yet.
    private static void EditOrPlan(Session session, string path, string description, Func<string, string> change)
    {
        if (File.Exists(path))
        {
            session.Edit(path, description, change);
        }
        else if (session.DryRun)
        {
            session.Record(new ReportStep("edit", path, "planned", description));
        }
        else
        {
            session.Skip("edit", path, "the file does not exist: load the files module where the module's tests load the module");
        }
    }

    /// <summary>Puts the files module into the host the first time an entity gets files. True when this run did it.</summary>
    private static bool WireFilesIntoHost(Session session, string root)
    {
        const string ByHand = "modules.AddModule(new FilesModule(builder.Configuration)) with the package " + FilesPackage;
        if (HostWiring.FindHostProject(root, out _) is not { } host)
        {
            session.Skip("edit", "host project", "no *.Host project under src: the host needs the files module: " + ByHand);
            return false;
        }

        var program = Path.Combine(Path.GetDirectoryName(host)!, "Program.cs");
        if (!File.Exists(program))
        {
            session.Skip("edit", program, "the host has no Program.cs: add the files module by hand: " + ByHand);
            return false;
        }

        if (File.ReadAllText(program).Contains("new FilesModule(", StringComparison.Ordinal))
        {
            session.Skip("edit", program, "the host has the files module already");
            return false;
        }

        session.Edit(host, "reference " + FilesPackage, static xml => HostWiring.AddPackageReference(xml, FilesPackage));
        var wiredProgram = session.Edit(program, "the files module", HostWiring.AddFiles);
        var notice = Path.Combine(root, "THIRD-PARTY.md");
        if (File.Exists(notice))
        {
            session.Edit(notice, "the licence of " + FilesPackage, static text => HostWiring.AddLicenceRow(text, FilesPackage, "Apache-2.0", "the files that people attach to records"));
        }
        else
        {
            session.Skip("edit", notice, "the application has no THIRD-PARTY.md (an application made before the template wrote one): list " + FilesPackage + " (Apache-2.0) in your licence list");
        }

        // Whether this run put the files module into Program.cs, whatever fails after it: a repeat finds it there and would not name the migration.
        return wiredProgram;
    }

    /// <summary>
    /// The entity's definition for the web project (made by <c>entity add --ui</c>) says <c>attachments: true</c>, so that its screens get a Files part. The screens of an entity that exist are not rewritten (the
    /// tool never overwrites a file that differs): a person who wants the part there adds it, or deletes the page and writes it again.
    /// </summary>
    private static void MarkDefinition(Session session, string moduleFolder, FilesOwner owner)
    {
        var path = WebDefinition.PathOf(moduleFolder, owner.Entity);
        if (!File.Exists(path) || WebDefinition.HasAttachments(path))
        {
            return;
        }

        System.Text.Json.Nodes.JsonNode? parsed;
        try
        {
            parsed = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path));
        }
        catch (System.Text.Json.JsonException)
        {
            // The files are written already: say what is left to do instead of stopping the answer, which names the migration.
            session.Next.Add($"{path} is not valid JSON, so it was not marked: fix it and add \"attachments\": true by hand (or run entity add {owner.Entity} --ui again)");
            return;
        }

        if (parsed is not System.Text.Json.Nodes.JsonObject definition || !(definition["definitionVersion"] is System.Text.Json.Nodes.JsonValue number && number.TryGetValue<int>(out var version) && version >= 2))
        {
            session.Next.Add($"the web definition of {owner.Entity} is of version 1, which cannot show the files: its screens have no Files part until the application's web packages read version 2");
            return;
        }

        definition["attachments"] = true;
        var text = definition.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, IndentSize = 2 }) + "\n";
        session.ReplaceFile(path, text, "the definition of " + owner.Entity + " for the web project: attachments");
        session.Next.Add($"the Files part of {owner.Entity} in the web project: a page that was written before gets it by hand (add RecordFiles to its related parts), or delete the page and run eolent web sync and the screens command again");
    }

    private static void AttachmentsMigration(Session session, bool wired)
    {
        if (wired)
        {
            session.Next.Add("eolent migrations add AddFiles   (the tables of the files module), then dotnet restore and commit the packages.lock.json files that change");
        }
    }

    private static void AttachmentsNext(Session session, string root, FilesOwner owner, bool wired)
    {
        AttachmentsMigration(session, wired);

        var compose = Path.Combine(root, "deploy", "compose.yaml");
        if (File.Exists(compose) && !File.ReadAllText(compose).Contains("Eolent__Files__Folder", StringComparison.Ordinal))
        {
            session.Next.Add("the deployment of this application was made before files existed, and its host does not start in Production without a folder for them: take the volume files and Eolent__Files__Folder of compose.yaml, the line that makes /files in the Dockerfile, and the backup, restore and restore-drill scripts with lib.sh from a new application (eolent new), so that the backup covers the files");
        }

        session.Next.Add($"a person with {owner.Module}.{owner.Plural}.Read lists and downloads the files of a {owner.Entity} (GET {owner.Path}/files), one with {owner.Module}.{owner.Plural}.Update adds and removes them; the largest file and the allowed types are the settings Files.Upload.MaxBytes and Files.Upload.AllowedTypes");
        session.Next.Add($"when a {owner.Entity} has a state in which it refuses an update, refuse its files in that state too: BeforeChange in {owner.ClassName}.cs");
        session.Next.Add($"deleting a {owner.Entity} through the unit of work removes its files; where rows go another way (ExecuteDelete, SQL) call IRecordFiles.RemoveAllAsync");
    }

    /// <summary>Adds the registration of the entity at the end of <c>ConfigureServices</c>, with its usings.</summary>
    private static string AddFilesRegistration(string code, FilesOwner owner)
    {
        ArgumentNullException.ThrowIfNull(code);
        var start = $"services.AddRecordFiles<{owner.Entity}>(";
        if (code.Contains(start, StringComparison.Ordinal))
        {
            return code;
        }

        var call = $"{start}{owner.Module}Endpoints.Module, static record => record.Id);";
        var signature = code.IndexOf("ConfigureServices(IServiceCollection services)", StringComparison.Ordinal);
        var end = signature < 0 ? -1 : code.IndexOf("\n    }\n", signature, StringComparison.Ordinal);
        if (end < 0)
        {
            throw new InvalidOperationException($"this does not look like the module class of the template; add {call} to ConfigureServices by hand.");
        }

        code = code.Insert(end, "\n        " + call);
        return HostWiring.AddUsing(HostWiring.AddUsing(code, "Eolent.Files.Api"), owner.Ns + ".Domain");
    }

    private static readonly JsonSerializerOptions DependencyJson = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Adds a module to the manifest's <c>dependencies</c> (before <c>permissions</c> when the manifest has none yet); one that is listed is left as it is.</summary>
    internal static string AddDependency(string json, string name, string versionRange)
    {
        JsonObject manifest;
        try
        {
            manifest = JsonNode.Parse(json) as JsonObject ?? throw new InvalidOperationException("module.json is not a JSON object.");
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("module.json is not JSON: " + exception.Message);
        }

        if (manifest["dependencies"] is not JsonArray dependencies)
        {
            dependencies = [];
            var at = manifest.IndexOf("permissions");
            manifest.Insert(at < 0 ? manifest.Count : at, "dependencies", dependencies);
        }

        if (dependencies.Any(d => d?["name"]?.GetValue<string>() == name))
        {
            return json;
        }

        dependencies.Add((JsonNode)new JsonObject { ["name"] = name, ["versionRange"] = versionRange });
        var text = manifest.ToJsonString(DependencyJson);
        return json.EndsWith('\n') ? text + "\n" : text;
    }

    /// <summary>Gives the module's test host the files module, the audit module it needs and a folder that goes with the host.</summary>
    internal static string AddFilesToTestHost(string code, string module)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (code.Contains("new FilesModule(", StringComparison.Ordinal))
        {
            return code;
        }

        var audit = code.Contains("new AuditModule(", StringComparison.Ordinal);
        code = InsertBefore(code, $"AddModule(new {module}Module())", (audit ? string.Empty : "AddModule(new AuditModule()).") + "AddModule(new FilesModule(new FilesOptions { Folder = _files })).");
        code = InsertAfter(code, "    private readonly TestTokenIssuer _issuer = new();\n", "    private readonly string _files = Path.Combine(Path.GetTempPath(), \"eolent-api-tests-files-\" + Guid.NewGuid().ToString(\"N\"));\n");
        code = InsertAfter(code, "        _issuer.Dispose();\n", "        if (Directory.Exists(_files))\n        {\n            Directory.Delete(_files, true);\n        }\n");
        if (!code.Contains("AddEolentAudit(", StringComparison.Ordinal))
        {
            code = InsertBefore(code, "builder.Services.AddEolentTestAuthentication(", "builder.Services.AddEolentAudit();\n        ");
        }

        foreach (var ns in new[] { "System.IO", "Eolent.Audit.Api", "Eolent.Files.Api", "Eolent.Files.Application" })
        {
            code = HostWiring.AddUsing(code, ns);
        }

        return code;
    }

    /// <summary>Loads the files module in the module's manifest test, because the manifest now depends on it.</summary>
    internal static string AddFilesToManifestTest(string code, string module)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (code.Contains("new FilesModule(", StringComparison.Ordinal))
        {
            return code;
        }

        code = InsertBefore(code, $"AddModule(new {module}Module())", "AddModule(new FilesModule(new FilesOptions())).");
        return HostWiring.AddUsing(HostWiring.AddUsing(code, "Eolent.Files.Api"), "Eolent.Files.Application");
    }

    private static string InsertBefore(string code, string anchor, string text)
    {
        var at = code.IndexOf(anchor, StringComparison.Ordinal);
        return at < 0 ? throw new InvalidOperationException($"no \"{anchor.Trim()}\" found; add by hand before it: {text.Trim()}") : code.Insert(at, text);
    }

    private static string InsertAfter(string code, string anchor, string text)
    {
        var at = code.IndexOf(anchor, StringComparison.Ordinal);
        return at < 0 ? throw new InvalidOperationException($"no \"{anchor.Trim()}\" found; add by hand after it: {text.Trim()}") : code.Insert(at + anchor.Length, text);
    }

    private static string FilesEndpointsCode(FilesOwner owner) => $$"""
        using System;
        using Eolent.Files.Api;
        using {{owner.Ns}}.Application;
        using Microsoft.AspNetCore.Routing;
        using Microsoft.Extensions.DependencyInjection;

        namespace {{owner.Ns}}.Api;

        /// <summary>
        /// The files of a {{owner.Entity}} (spec/files.md): list, add, download and remove under its path. The files module does the work; this module says which record they belong to and which permission it takes.
        /// </summary>
        public static class {{owner.ClassName}}
        {
            /// <summary>Maps the operations under <c>{{owner.Path}}/files</c>.</summary>
            public static IEndpointRouteBuilder {{owner.MapMethod}}(this IEndpointRouteBuilder endpoints)
            {
                ArgumentNullException.ThrowIfNull(endpoints);
                return endpoints.MapRecordFiles(new RecordFilesOperations
                {
                    Module = {{owner.Module}}Endpoints.Module,
                    Entity = "{{owner.Entity}}",
                    RecordPath = "{{owner.Path}}",
                    OperationPrefix = "{{owner.Module.ToLowerInvariant()}}{{owner.Entity}}Files",
                    ReadPermission = "{{owner.Module}}.{{owner.Plural}}.Read",
                    UpdatePermission = "{{owner.Module}}.{{owner.Plural}}.Update",

                    // The record by the rules of its own Get: a rule about which records a person sees belongs into the service, so that it holds for the files too. An id that is not a UUID names nothing.
                    FindRecord = static async (context, text) =>
                    {
                        if (!Guid.TryParse(text, out var id))
                        {
                            return null;
                        }

                        var entity = await context.RequestServices.GetRequiredService<{{owner.Entity}}Service>().GetRequiredAsync(id, context.RequestAborted).ConfigureAwait(false);
                        return entity.Id.ToString("D");
                    },
                });
            }
        }

        """.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string FilesTestCode(FilesOwner owner)
    {
        var host = owner.Module + "ApiHost";
        var route = owner.Path[..owner.Path.LastIndexOf('/')];
        var deleted = owner.Delete
            ? $$"""

                [Fact]
                public async Task The_files_go_with_the_{{owner.Key}}()
                {
                    await using var host = new {{host}}();
                    var id = await AddAsync(host, {{host}}.TenantA);
                    using var client = host.Client({{host}}.AdminA, {{host}}.TenantA);
                    await UploadAsync(client, id);
                    using var request = new HttpRequestMessage(HttpMethod.Delete, new Uri($"{{route}}/{id}", UriKind.Relative));
                    request.Headers.TryAddWithoutValidation("If-Match", "*");
                    using var deleted = await client.SendAsync(request);
                    Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
                    await host.InTenantAsync({{host}}.TenantA, static context => Assert.Empty(context.Set<StoredFile>()));
                }

            """
            : string.Empty;
        // A delete that keeps the row keeps its files too, hidden with the record: a restore brings them back, a purge removes them (hub ADR 0039 decision 5).
        if (owner.Soft)
        {
            deleted = $$"""

                [Fact]
                public async Task The_files_are_hidden_with_a_deleted_{{owner.Key}}_come_back_with_a_restore_and_go_with_a_purge()
                {
                    await using var host = new {{host}}();
                    var id = await AddAsync(host, {{host}}.TenantA);
                    using var client = host.Client({{host}}.AdminA, {{host}}.TenantA);
                    await UploadAsync(client, id);
                    using (var request = new HttpRequestMessage(HttpMethod.Delete, new Uri($"{{route}}/{id}", UriKind.Relative)))
                    {
                        request.Headers.TryAddWithoutValidation("If-Match", "*");
                        using var deleted = await client.SendAsync(request);
                        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
                    }

                    using (var hidden = await client.GetAsync(Files(id)))
                    {
                        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
                    }

                    await host.InTenantAsync({{host}}.TenantA, static context => Assert.Single(context.Set<StoredFile>()));
                    using (var restored = await client.PostAsync(new Uri($"{{route}}/{id}/actions/restore", UriKind.Relative), null))
                    {
                        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
                    }

                    Assert.Equal(1, await CountAsync(client, id));
                    using (var request = new HttpRequestMessage(HttpMethod.Delete, new Uri($"{{route}}/{id}", UriKind.Relative)))
                    {
                        request.Headers.TryAddWithoutValidation("If-Match", "*");
                        using var deleted = await client.SendAsync(request);
                        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
                    }

                    using (var purged = await client.PostAsync(new Uri($"{{route}}/{id}/actions/purge", UriKind.Relative), null))
                    {
                        Assert.Equal(HttpStatusCode.NoContent, purged.StatusCode);
                    }

                    await host.InTenantAsync({{host}}.TenantA, static context => Assert.Empty(context.Set<StoredFile>()));
                }

            """;
        }

        return $$"""
            using System;
            using System.Net;
            using System.Net.Http;
            using System.Text;
            using System.Threading.Tasks;
            {{(owner.Delete ? "using Eolent.Files.Domain;\n" : string.Empty)}}using {{owner.Ns}}.Domain;

            namespace {{owner.Ns}}.Tests;

            /// <summary>The files of a {{owner.Entity}} over HTTP: who may see and change the record may see and change its files, and nobody else finds them.</summary>
            public sealed class {{owner.Entity}}FilesTests
            {
                private const string Text = "%PDF-1.7 the content";

                // A {{owner.Entity}} of the tenant, added through the data layer.
                private static async Task<Guid> AddAsync({{host}} host, Guid tenant)
                {
                    var id = Guid.CreateVersion7();
                    var now = DateTimeOffset.UtcNow;
                    await host.InTenantAsync(tenant, context => context.Set<{{owner.Entity}}>().Add(new {{owner.Entity}} { Id = id, {{owner.RowKey}}CreatedAt = now, UpdatedAt = now }));
                    return id;
                }

                private static Uri Files(Guid record, string rest = "") => new($"{{route}}/{record}/files{rest}", UriKind.Relative);

                private static MultipartFormDataContent Upload() => new() { { new ByteArrayContent(Encoding.UTF8.GetBytes(Text)), "file", "contract.pdf" } };

                private static async Task<Guid> UploadAsync(HttpClient client, Guid record)
                {
                    using var body = Upload();
                    using var added = await client.PostAsync(Files(record), body);
                    Assert.Equal(HttpStatusCode.Created, added.StatusCode);
                    return (await {{host}}.ReadAsync(added)).GetProperty("id").GetGuid();
                }

                private static async Task<int> CountAsync(HttpClient client, Guid record)
                {
                    using var list = await client.GetAsync(Files(record));
                    Assert.Equal(HttpStatusCode.OK, list.StatusCode);
                    return (await {{host}}.ReadAsync(list)).GetProperty("items").GetArrayLength();
                }

                // Every operation on the file answers the status.
                private static async Task AssertEveryOperationAsync(HttpClient client, Guid record, Guid file, HttpStatusCode expected)
                {
                    using var download = await client.GetAsync(Files(record, $"/{file}/content"));
                    Assert.Equal(expected, download.StatusCode);
                    using var remove = await client.DeleteAsync(Files(record, $"/{file}"));
                    Assert.Equal(expected, remove.StatusCode);
                }

                // The same for the operations on the record's files as a whole.
                private static async Task AssertListAndAddAsync(HttpClient client, Guid record, HttpStatusCode expected)
                {
                    using var list = await client.GetAsync(Files(record));
                    Assert.Equal(expected, list.StatusCode);
                    using var body = Upload();
                    using var add = await client.PostAsync(Files(record), body);
                    Assert.Equal(expected, add.StatusCode);
                }

                [Fact]
                public async Task A_person_with_the_permissions_adds_downloads_and_removes_a_file()
                {
                    await using var host = new {{host}}();
                    var id = await AddAsync(host, {{host}}.TenantA);
                    using var client = host.Client({{host}}.AdminA, {{host}}.TenantA);
                    var file = await UploadAsync(client, id);
                    Assert.Equal(1, await CountAsync(client, id));
                    using (var download = await client.GetAsync(Files(id, $"/{file}/content")))
                    {
                        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
                        Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
                        Assert.Equal(Text, await download.Content.ReadAsStringAsync());
                    }

                    using var removed = await client.DeleteAsync(Files(id, $"/{file}"));
                    Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
                    Assert.Equal(0, await CountAsync(client, id));
                }

                [Fact]
                public async Task A_person_without_the_permissions_is_refused()
                {
                    await using var host = new {{host}}();
                    var id = await AddAsync(host, {{host}}.TenantA);
                    using var owner = host.Client({{host}}.AdminA, {{host}}.TenantA);
                    var file = await UploadAsync(owner, id);
                    using var client = host.Client({{host}}.NoRoleA, {{host}}.TenantA);
                    await AssertListAndAddAsync(client, id, HttpStatusCode.Forbidden);
                    await AssertEveryOperationAsync(client, id, file, HttpStatusCode.Forbidden);
                    Assert.Equal(1, await CountAsync(owner, id));
                }

                [Fact]
                public async Task Another_tenant_does_not_find_the_files()
                {
                    await using var host = new {{host}}();
                    var id = await AddAsync(host, {{host}}.TenantA);
                    using var owner = host.Client({{host}}.AdminA, {{host}}.TenantA);
                    var file = await UploadAsync(owner, id);
                    using var client = host.Client({{host}}.AdminB, {{host}}.TenantB);
                    await AssertListAndAddAsync(client, id, HttpStatusCode.NotFound);
                    await AssertEveryOperationAsync(client, id, file, HttpStatusCode.NotFound);

                    // Not under a {{owner.Entity}} of its own either.
                    var own = await AddAsync(host, {{host}}.TenantB);
                    await AssertEveryOperationAsync(client, own, file, HttpStatusCode.NotFound);
                    Assert.Equal(1, await CountAsync(owner, id));
                }

                [Fact]
                public async Task A_file_is_not_found_under_another_{{owner.Key}}()
                {
                    await using var host = new {{host}}();
                    var id = await AddAsync(host, {{host}}.TenantA);
                    var other = await AddAsync(host, {{host}}.TenantA);
                    using var client = host.Client({{host}}.AdminA, {{host}}.TenantA);
                    var file = await UploadAsync(client, id);
                    await AssertEveryOperationAsync(client, other, file, HttpStatusCode.NotFound);
                    Assert.Equal(1, await CountAsync(client, id));
                }
            {{deleted.TrimEnd('\n')}}
            }

            """.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("    }\n\n}\n", "    }\n}\n", StringComparison.Ordinal);
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Eolent.Cli;

/// <summary>The files that the import of an entity adds to its module: the operation (Api), the reads it needs (Infrastructure) and its tests.</summary>
internal static class ImportCode
{
    /// <summary>Whether the import of the entity reads the database: by its key, or to name a linked record.</summary>
    public static bool HasQueries(ImportShape shape) => shape.Key is not null || shape.Links.Any(static l => l.Name is not null);

    private static string Text(string code) => code.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string MethodOf(ImportLink link) => "Find" + link.Property[..^2] + "Async";

    private static string Usings(IEnumerable<string> namespaces)
        => string.Concat(namespaces.Distinct(StringComparer.Ordinal)
            .OrderBy(static n => n.StartsWith("System", StringComparison.Ordinal) ? 0 : 1).ThenBy(static n => n, StringComparer.Ordinal)
            .Select(static n => "using " + n + ";\n"));

    private static string KeyType(EntityField field) => field.Type == FieldType.String ? "string" : field.Clr;

    private static string KeyArgument(EntityField field) => "request." + field.Name + (field.Type == FieldType.String ? "!" : "!.Value");

    /// <summary><c>Infrastructure/{Entity}ImportQueries.cs</c>.</summary>
    public static string Queries(string ns, ImportShape shape)
    {
        var members = new List<string>();
        var usings = new List<string> { "System", "System.Linq", "System.Threading", "System.Threading.Tasks", "Eolent.Kernel.Data", ns + ".Domain", "Microsoft.EntityFrameworkCore" };
        if (shape.Key is { } key)
        {
            var parameters = (key.Parent is { } parent ? $"Guid {parent.Wire}, " : string.Empty) + $"{KeyType(key.Field)} {key.Field.Wire}";
            var where = (key.Parent is { } within ? $"x.{within.Name} == {within.Wire} && " : string.Empty) + $"x.{key.Field.Name} == {key.Field.Wire}";
            members.Add($$"""
                    /// <summary>The id of the {{shape.Entity}} with this key, among the rows the caller can see; null when there is none.</summary>
                    public Task<Guid?> FindByKeyAsync({{parameters}}, CancellationToken cancellationToken)
                        => _context.Set<{{shape.Entity}}>().Where(x => {{where}}).Select(static x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken);
                """);
        }

        var texts = false;
        foreach (var link in shape.Links.Where(static l => l.Name is not null))
        {
            usings.Add("System.Collections.Generic");
            var name = link.Name!;
            var summary = $"    /// <summary>The rows of {link.Target} that the caller can see and that a text of <c>{link.Text}</c> names{(name.Kind == ImportNameKind.Lookup ? " by their code or name" : " by their " + char.ToLowerInvariant(name.Property[0]) + name.Property[1..])}; the texts come trimmed and in lower case.</summary>\n";
            var signature = $"    public async Task<IReadOnlyList<(string Name, Guid Id)>> {MethodOf(link)}(IReadOnlyList<string> names, CancellationToken cancellationToken)\n    {{\n";
            string body;
            if (name.Kind == ImportNameKind.Lookup)
            {
                texts = true;
                body = $"        var found = await _context.Set<{link.Target}>()\n            .Where(x => names.Contains(x.Code.Trim().ToLower()) || names.Contains(x.Name.Trim().ToLower()))\n            .Select(static x => new {{ x.Code, x.Name, x.Id }})\n            .ToListAsync(cancellationToken).ConfigureAwait(false);\n        return [.. found.SelectMany(static x => new[] {{ (x.Code, x.Id), (x.Name, x.Id) }})];\n";
            }
            else if (name.Type == FieldType.String)
            {
                texts = true;
                var present = name.Optional ? $"x.{name.Property} != null && " : string.Empty;
                var value = $"x.{name.Property}{(name.Optional ? "!" : string.Empty)}";
                body = $"        var found = await _context.Set<{link.Target}>()\n            .Where(x => {present}names.Contains({value}.Trim().ToLower()))\n            .Select(static x => new {{ Name = {value}, x.Id }})\n            .ToListAsync(cancellationToken).ConfigureAwait(false);\n        return [.. found.Select(static x => (x.Name, x.Id))];\n";
            }
            else
            {
                usings.Add("System.Globalization");
                var clr = name.Type == FieldType.Guid ? "Guid" : name.Type == FieldType.Int ? "int" : "long";
                var parse = name.Type == FieldType.Guid ? "Guid.TryParse(text, out var value)" : $"{clr}.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)";
                var property = name.Optional ? $"x.{name.Property}!.Value" : $"x.{name.Property}";
                var present = name.Optional ? $"x.{name.Property} != null && " : string.Empty;
                var format = name.Type == FieldType.Guid ? "x.Key.ToString(\"D\")" : "x.Key.ToString(CultureInfo.InvariantCulture)";
                body = $"        var keys = names.Select(static text => {parse} ? value : ({clr}?)null).OfType<{clr}>().ToList();\n        var found = await _context.Set<{link.Target}>()\n            .Where(x => {present}keys.Contains({property}))\n            .Select(static x => new {{ Key = {property}, x.Id }})\n            .ToListAsync(cancellationToken).ConfigureAwait(false);\n        return [.. found.Select(static x => ({format}, x.Id))];\n";
            }

            members.Add(summary + signature + body + "    }");
        }

        var code = Usings(usings) + $$"""

            namespace {{ns}}.Infrastructure;

            /// <summary>What the import of {{shape.Entity}} reads: through the application's context, so the tenant, the record access and a soft delete decide what a row can name.</summary>
            public sealed class {{shape.Entity}}ImportQueries
            {
                private readonly EolentDbContext _context;

                /// <summary>Creates the queries of one request.</summary>
                public {{shape.Entity}}ImportQueries(EolentDbContext context)
                {
                    ArgumentNullException.ThrowIfNull(context);
                    _context = context;
                }


            """;
        var all = string.Join("\n\n", members.Select(static m => m.TrimEnd('\n'))) + "\n";
        if (texts)
        {
            all = "#pragma warning disable CA1304, CA1311, CA1862 // The calls are translated to the database.\n" + all + "#pragma warning restore CA1304, CA1311, CA1862\n";
        }

        return Text(code) + Text(all) + "}\n";
    }

    /// <summary><c>Api/{Entity}Import.cs</c>: the operation, mapped with the kernel's <c>MapImport</c>.</summary>
    public static string Endpoint(string ns, string module, ImportShape shape, string operationPrefix)
    {
        var entity = shape.Entity;
        var usings = new List<string> { "System", "Eolent.Kernel.AspNetCore", "Eolent.Kernel.Validation", ns + ".Application", "Microsoft.AspNetCore.Routing", "Microsoft.Extensions.DependencyInjection" };
        var members = new StringBuilder();
        if (shape.Key is { } key)
        {
            var wire = key.Field.Wire;
            var of = key.Parent is { } parent
                ? $"request.{key.Field.Name} is null || request.{parent.Name} is null ? null : (request.{parent.Name}.Value, {KeyArgument(key.Field).TrimEnd('!')})"
                : "request." + key.Field.Name;
            var arguments = (key.Parent is { } within ? $"request.{within.Name}!.Value, " : string.Empty) + KeyArgument(key.Field);
            members.Append(CultureInfo.InvariantCulture, $$"""

                            // A row whose {{wire}} a record already has is left out of the import and counted as skipped.
                            Key = new()
                            {
                                Property = "{{wire}}",
                                Of = static request => {{of}},
                                Find = static async (services, request, cancellationToken) => await Queries(services).FindByKeyAsync({{arguments}}, cancellationToken).ConfigureAwait(false),
                            },
                """);
        }

        var named = shape.Links.Where(static l => l.Name is not null).ToList();
        if (named.Count > 0 || shape.Department is not null)
        {
            if (named.Count > 0)
            {
                usings.Add("System.Linq");
            }

            members.Append("\n\n            // A row may name a linked record by a text instead of its id.\n            References =\n            [");
            foreach (var link in named)
            {
                var self = link.Self ? "\n                    SelfReference = true," : string.Empty;
                members.Append(CultureInfo.InvariantCulture, $$"""

                                    new ImportReference
                                    {
                                        IdProperty = "{{char.ToLowerInvariant(link.Property[0]) + link.Property[1..]}}",{{self}}
                                        Find = static async (services, names, cancellationToken) =>
                                            [.. (await Queries(services).{{MethodOf(link)}}(names, cancellationToken).ConfigureAwait(false)).Select(static m => new ImportMatch(m.Name, m.Id))],
                                    },
                    """);
            }

            if (shape.Department is { } owned)
            {
                members.Append(CultureInfo.InvariantCulture, $"\n                ImportReferences.Department(\"{owned}\"),");
            }

            members.Append("\n            ],");
        }

        if (shape.Secrets.Count > 0)
        {
            var secrets = string.Join(", ", shape.Secrets.Select(static s => "\"" + char.ToLowerInvariant(s[0]) + s[1..] + "\""));
            members.Append(CultureInfo.InvariantCulture, $"\n\n            // A secret never comes in by an import: a row that has one is refused.\n            SecretProperties = [{secrets}],");
        }

        var queries = string.Empty;
        if (HasQueries(shape))
        {
            usings.Add(ns + ".Infrastructure");
            queries = $"\n\n    private static {entity}ImportQueries Queries(IServiceProvider services) => ActivatorUtilities.CreateInstance<{entity}ImportQueries>(services);";
        }

        var path = "/api/v1/" + shape.Plural.ToLowerInvariant();
        var head = Usings(usings) + $$"""

            namespace {{ns}}.Api;

            /// <summary>The import of {{entity}} (spec/import.md): <c>POST {{path}}/actions/import</c> creates many rows in one unit of work, or checks them. The kernel does the work; this says how one row is created.</summary>
            public static class {{entity}}Import
            {
                /// <summary>Maps the import.</summary>
                public static IEndpointRouteBuilder Map{{entity}}Import(this IEndpointRouteBuilder endpoints)
                {
                    ArgumentNullException.ThrowIfNull(endpoints);
                    return endpoints.MapImport(new ImportAction<Create{{entity}}>
                    {
                        Module = {{module}}Endpoints.Module,
                        Entity = "{{entity}}",
                        CollectionPath = "{{path}}",
                        OperationPrefix = "{{operationPrefix}}",
                        ImportPermission = "{{module}}.{{shape.Plural}}.Import",
                        CreatePermission = "{{module}}.{{shape.Plural}}.Create",
                        Validate = static request => new Create{{entity}}Validator().Validate(request).ThrowIfInvalid(),
                        Create = static async (services, request, cancellationToken) => (await services.GetRequiredService<{{entity}}Service>().CreateAsync(request, cancellationToken).ConfigureAwait(false)).Id,
            """;
        return Text(head) + Text(members.ToString()) + "\n        });\n    }" + queries + "\n}\n";
    }

    /// <summary><c>{Module}ImportServer.cs</c>: the database server that the import tests of the module share.</summary>
    public static string Server(string ns, string module, bool sqlServer)
    {
        var server = sqlServer ? "SqlServerTestServer" : "PostgreSqlTestServer";
        var use = sqlServer ? "UseEolentSqlServer" : "UseEolentPostgreSql";
        var provider = sqlServer ? "SqlServer" : "PostgreSql";
        var host = module + "ApiHost";
        return Text($$"""
            using System;
            using System.Threading.Tasks;
            using Eolent.Kernel.Audit;
            using Eolent.Kernel.Data.{{provider}};
            using DotNet.Testcontainers.Configurations;
            using Eolent.Kernel.Testing.Data.{{provider}};

            namespace {{ns}}.Tests;

            /// <summary>One database server (a container: the tests need Docker) for all import tests of the module.</summary>
            public sealed class {{module}}ImportServer : IAsyncLifetime, IAsyncDisposable
            {
                private readonly {{server}} _server = new();

                /// <summary>The module in a host over a database of its own.</summary>
                public {{host}} Host()
                {
                    var connection = _server.EmptyDatabase("import" + Guid.NewGuid().ToString("N"));
                    return new {{host}}(options => options.{{use}}(connection));
                }

                /// <inheritdoc />
                public Task InitializeAsync() => DockerFactAttribute.Missing is null ? _server.StartAsync() : Task.CompletedTask;

                /// <inheritdoc />
                public ValueTask DisposeAsync() => _server.DisposeAsync();

                Task IAsyncLifetime.DisposeAsync() => DisposeAsync().AsTask();
            }

            /// <summary>The import tests that share <see cref="{{module}}ImportServer"/>.</summary>
            [CollectionDefinition(Name)]
            public sealed class {{module}}ImportGroup : ICollectionFixture<{{module}}ImportServer>
            {
                /// <summary>The name of the group.</summary>
                public const string Name = "{{module}} import";
            }

            /// <summary>Takes the audit entry of an import, in a test host that loads no audit module (which then records it instead).</summary>
            public sealed class {{module}}ImportAuditTrail : IAuditTrail
            {
                /// <inheritdoc />
                public void RecordAction(string moduleName, string entity, string? resourceId, string action)
                {
                }

                /// <inheritdoc />
                public void RecordImport(string moduleName, string entity, int count)
                {
                }
            }

            /// <summary>A test that needs Docker: skipped, with the reason, on a computer where Docker is not reachable. In CI (the variable <c>CI</c> is set) it is never skipped, so it fails there.</summary>
            [AttributeUsage(AttributeTargets.Method)]
            public sealed class DockerFactAttribute : FactAttribute
            {
                /// <summary>Skips the test when <see cref="Missing"/> gives a reason.</summary>
                public DockerFactAttribute() => Skip = Missing;

                /// <summary>Why the tests that need Docker do not run here, or null when they run. Testcontainers asks every Docker endpoint it knows for an answer; the property below is null when none gave one.</summary>
                public static string? Missing { get; } =
                    string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")) && TestcontainersSettings.OS.DockerEndpointAuthConfig is null
                        ? "Docker is not reachable, so this test did not run: start Docker to run it (in CI it fails instead)."
                        : null;
            }

            """);
    }

    /// <summary><c>{Entity}ImportTests.cs</c>: the import over a real database, which its batch needs.</summary>
    public static string Tests(string ns, string module, ImportShape shape)
    {
        var entity = shape.Entity;
        var host = module + "ApiHost";
        var path = "/api/v1/" + shape.Plural.ToLowerInvariant() + "/actions/import";
        var links = shape.Links.Where(static l => !l.Self).ToList();
        var linked = links.Select(static l => l.Property).Concat(shape.Links.Where(static l => l.Self).Select(static l => l.Property)).ToHashSet(StringComparer.Ordinal);
        var values = string.Join("\n", shape.Fields.Where(f => !f.IsSecret && !linked.Contains(f.Name) && (shape.Department is null || f.Name != "DepartmentId")).Select(static f => $"        [\"{f.Wire}\"] = {f.Sample},"));

        var setup = new StringBuilder();
        foreach (var link in links)
        {
            var local = "referred" + link.Property[..^2];
            var name = link.Name;
            var byText = name is { Kind: ImportNameKind.Lookup } || name?.Type == FieldType.String;
            var set = !byText ? string.Empty : name!.Kind == ImportNameKind.Lookup ? "Name = \"Alpha\", Code = \"Alpha\", " : $"{name.Property} = \"Alpha\", ";
            setup.Append(CultureInfo.InvariantCulture, $"        var {local} = Guid.CreateVersion7();\n        await host.InTenantAsync({host}.TenantA, context => context.Set<{link.Target}>().Add(new {link.Target} {{ Id = {local}, {set}CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow }}));\n");
            setup.Append(CultureInfo.InvariantCulture, $"{(byText ? $"        row[\"{link.Text}\"] = \" alpha \";" : $"        row[\"{char.ToLowerInvariant(link.Property[0]) + link.Property[1..]}\"] = {local};")}\n");
        }

        // The sample department of the test host, named as a row names it; another name is not there.
        if (shape.Department is not null)
        {
            setup.Append("        row[\"department\"] = \" alpha \";\n");
        }

        var unknownDepartment = shape.Department is null
            ? string.Empty
            : "\n\n        row.Remove(\"noSuchProperty\");\n        row[\"department\"] = \"nobody\";\n        var unknown = await ImportAsync(client, true, row);\n        Assert.Contains(unknown.GetProperty(\"errors\").EnumerateArray(), static e => e.GetProperty(\"field\").GetString() == \"department\" && e.GetProperty(\"code\").GetString() == \"Eolent.Validation.UnknownValue\");";

        var again = shape.Key is null
            ? string.Empty
            : "\n\n        // The same row again: its key is there, so it is left out.\n        var again = await ImportAsync(client, false, row);\n        Assert.Equal(0, again.GetProperty(\"created\").GetInt32());\n        Assert.Equal(1, again.GetProperty(\"skipped\").GetInt32());";
        var code = $$"""
            using System;
            using System.Collections.Generic;
            using System.Net;
            using System.Net.Http;
            using System.Text.Json;
            using System.Threading.Tasks;
            {{(links.Count > 0 ? $"using {ns}.Domain;\n" : string.Empty)}}
            namespace {{ns}}.Tests;

            /// <summary>The import of {{entity}} on a real database: an import is one batch, which the in-memory provider cannot run. These tests need Docker: see <see cref="DockerFactAttribute"/>.</summary>
            [Trait("Category", "Database")]
            [Collection({{module}}ImportGroup.Name)]
            public sealed class {{entity}}ImportTests({{module}}ImportServer server)
            {
                private static Dictionary<string, object?> Row() => new()
                {
            {{values}}
                };

                private static async Task<JsonElement> ImportAsync(HttpClient client, bool dryRun, Dictionary<string, object?> row)
                {
                    using var response = await client.PostAsync(new Uri("{{path}}", UriKind.Relative), {{host}}.Json(new { dryRun, rows = new[] { row } }));
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    return await {{host}}.ReadAsync(response);
                }

                [DockerFact]
                public async Task A_row_is_checked_then_imported()
                {
                    await using var host = server.Host();
                    var row = Row();
            {{setup.ToString().TrimEnd('\n')}}
                    using var client = host.Client({{host}}.AdminA, {{host}}.TenantA);
                    var check = await ImportAsync(client, true, row);
                    Assert.Empty(check.GetProperty("errors").EnumerateArray());
                    Assert.Equal(1, check.GetProperty("wouldCreate").GetInt32());
                    var done = await ImportAsync(client, false, row);
                    Assert.Empty(done.GetProperty("errors").EnumerateArray());
                    Assert.Equal(1, done.GetProperty("created").GetInt32());{{again}}

                    row["noSuchProperty"] = "x";
                    var refused = await ImportAsync(client, false, row);
                    Assert.Contains(refused.GetProperty("errors").EnumerateArray(), static e => e.GetProperty("code").GetString() == "Eolent.Validation.UnknownValue");
                    Assert.Equal(0, refused.GetProperty("created").GetInt32());{{unknownDepartment}}
                }

                [DockerFact]
                public async Task A_person_without_the_permission_is_refused()
                {
                    await using var host = server.Host();
                    using var client = host.Client({{host}}.NoRoleA, {{host}}.TenantA);
                    using var response = await client.PostAsync(new Uri("{{path}}", UriKind.Relative), {{host}}.Json(new { dryRun = true, rows = new[] { Row() } }));
                    Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                }
            }

            """;
        return Text(code).Replace("\n\n        using var client = host.Client", "\n        using var client = host.Client", StringComparison.Ordinal);
    }
}

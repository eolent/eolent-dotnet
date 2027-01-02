using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Eolent.Cli;

/// <summary>
/// The files of one entity of a module, as text. The shape is that of the <c>eolent-module</c> template (the CI job <c>template</c> adds an entity to a generated module, builds it and runs its tests,
/// so the two cannot drift apart); what the template cannot do, a list of fields, is done here.
/// </summary>
internal static partial class EntityGenerator
{
    /// <summary>The files, as paths relative to the module's folder (<c>src/Prefix.Module</c>) or, for tests, to the solution (<c>tests/...</c>), with their text.</summary>
    public static IReadOnlyList<(string Path, string Text)> Files(string prefix, string module, EntityDefinition entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var ns = prefix + "." + module;
        string Fill(string template) => Tidy(Replace(template, prefix, module, entity));
        return
        [
            ($"{ns}.Domain/{entity.Name}.cs", Fill(DomainFile(entity))),
            ($"{ns}.Application/{entity.Name}Rules.cs", Fill(RulesFile(entity))),
            ($"{ns}.Application/{entity.Name}Store.cs", Fill(StoreInterfaceFile(entity))),
            ($"{ns}.Application/{entity.Name}Service.cs", Fill(ServiceFile(entity))),
            .. (Loads(entity) ? [($"{ns}.Application/{entity.Name}Load.cs", Fill(LoadFile(entity)))] : Array.Empty<(string, string)>()),
            .. (entity.Secrets.Count > 0 ? [($"{ns}.Application/{entity.Name}Secrets.cs", Fill(SecretsFile(entity)))] : Array.Empty<(string, string)>()),
            .. (entity.Lookup ? [($"{ns}.Application/{entity.Name}Seed.cs", Fill(SeedFile(entity)))] : Array.Empty<(string, string)>()),
            ($"{ns}.Contracts/{entity.Name}Lookup.cs", Fill(LookupFile)),
            ($"{ns}.Infrastructure/{entity.Name}Store.cs", Fill(InfrastructureFile(entity))),
            ($"{ns}.Api/{entity.Name}Endpoints.cs", Fill(EndpointsFile(entity))),
            ($"../../tests/{ns}.Tests/Memory{entity.Name}Store.cs", Fill(MemoryStoreFile(entity))),
            ($"../../tests/{ns}.Tests/{entity.Name}ServiceTests.cs", Fill(ServiceTestsFile(entity))),
            ($"../../tests/{ns}.Tests/{entity.Name}StoreTests.cs", OwnedStoreTests(entity, Fill(StoreTestsFile(entity)))),
            ($"../../tests/{ns}.Tests/{entity.Name}ApiTests.cs", Fill(ApiTestGenerator.TestsFile(entity))),
        ];
    }

    // A part that an entity does not have (no reference field, no delete) leaves its line empty: no two blank lines in a row, and none after an opening or before a closing brace.
    private static readonly System.Text.RegularExpressions.Regex ExtraBlankLines = new(@"\n([ \t]*\n)+(?=[ \t]*\n)|(?<=\{[ \t]*\n)([ \t]*\n)+|\n([ \t]*\n)+(?=[ \t]*\}|[ \t]*\)[;,]?[ \t]*\n)", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // The store tests add rows with no caller: an owned entity needs the system context for that, next to the tenant.
    private static string OwnedStoreTests(EntityDefinition entity, string text)
        => entity.Owned is null
            ? text
            : text.Replace("AmbientTenantContext.Use(", entity.Name + "OwnedScope.Use(", StringComparison.Ordinal).TrimEnd('\n') + $$"""


                /// <summary>The tenant of a test and the system context of the record access filter, as one scope.</summary>
                internal static class {{entity.Name}}OwnedScope
                {
                    public static IDisposable Use(Guid tenant) => new Both(AmbientTenantContext.Use(tenant), Eolent.Kernel.RecordAccess.AmbientRecordScope.UseSystem());

                    private sealed class Both(IDisposable tenant, IDisposable system) : IDisposable
                    {
                        public void Dispose()
                        {
                            system.Dispose();
                            tenant.Dispose();
                        }
                    }
                }

                """;

    private static string Tidy(string text) => ExtraBlankLines.Replace(text, "\n");

    // A marker stands alone on a line; with --delete it becomes the snippet (which starts with a blank line), without it the line is gone.
    private static readonly System.Text.RegularExpressions.Regex Marker = new(@"^[ \t]*@((?:Delete|Soft)\w+)@\r?\n", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly Dictionary<string, string> DeleteSnippets = new(StringComparer.Ordinal)
    {
        ["DeleteStore"] = "\n    /// <summary>Stops tracking the row and marks it for deletion; the unit of work saves that.</summary>\n    void Remove(@Entity@ entity);",
        ["DeleteInfra"] = "\n    /// <inheritdoc />\n    public void Remove(@Entity@ entity)\n    {\n        ArgumentNullException.ThrowIfNull(entity);\n        _context.Set<@Entity@>().Remove(entity);\n    }",
        ["DeleteService"] = "\n    /// <summary>Deletes a loaded @Entity@. The caller has already checked the precondition of the version.</summary>\n    public async Task DeleteAsync(@Entity@ entity, CancellationToken cancellationToken)\n    {\n        ArgumentNullException.ThrowIfNull(entity);\n        _store.Remove(entity);\n        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);\n    }",
        ["DeleteMap"] = "        endpoints.MapDelete(\"/api/v1/@segment@/{@idparam@}\", (Func<string, HttpContext, @Entity@Service, Task<IResult>>)DeleteAsync)\n            .RequirePermission(\"@Module@.@Plural@.@DeletePermission@\")\n            .EolentOperation(Module, \"@modulekey@@Plural@Delete\", Tenancy.TenantScoped, \"@Entity@\", \"Delete a @Entity@.\")\n            .RequiresIfMatch()\n            .Produces(StatusCodes.Status204NoContent);",
        ["DeleteHandler"] = "\n    private static async Task<IResult> DeleteAsync(string @idparam@, HttpContext context, @Entity@Service service)\n    {\n        var entity = await service.GetRequiredAsync(ParseId(@idparam@), context.RequestAborted).ConfigureAwait(false);\n\n        // The precondition comes before anything is deleted: a stale or missing If-Match is 412 or 428.\n        context.Request.CheckIfMatch(entity);\n        await service.DeleteAsync(entity, context.RequestAborted).ConfigureAwait(false);\n        return Results.NoContent();\n    }",
        ["DeleteApiTest"] = "\n        using (var removed = await b.DeleteAsync(row))\n        {\n            Assert.Equal(HttpStatusCode.NotFound, removed.StatusCode);\n        }",
        ["DeleteFake"] = "\n    /// <inheritdoc />\n    public void Remove(@Entity@ entity) => Rows.Remove(entity);",
        ["DeleteTest"] = "\n    [Fact]\n    public async Task A_deleted_@entity@_is_removed_and_committed()\n    {\n        var (service, store, unit) = Create();\n        var created = await service.CreateAsync(Valid(), CancellationToken.None);\n        await service.DeleteAsync(created, CancellationToken.None);\n        Assert.Empty(store.Rows);\n        Assert.Equal(2, unit.Commits);\n    }",
        ["DeleteStoreTest"] = "\n    [Fact]\n    public async Task A_removed_row_is_gone_after_the_save()\n    {\n        var database = Guid.NewGuid().ToString();\n        await AddAsync(database, TenantA, \"Alpha\", DateTimeOffset.UtcNow);\n        using var scope = AmbientTenantContext.Use(TenantA);\n        await using var context = Create(database);\n        var store = new Ef@Entity@Store(context);\n        var row = Assert.Single(await store.SearchAsync(string.Empty, 10, CancellationToken.None));\n        store.Remove(row);\n        await context.SaveChangesAsync();\n        Assert.Equal(0, await store.CountAsync(new @Entity@Filter(), CancellationToken.None));\n    }",

        // What an entity that is deleted by a flag adds (hub ADR 0039): the deleted list in the store and the service, restore and purge through the kernel's operations, the tests.
        ["SoftStore"] = "\n    /// <summary>A page of the current tenant's deleted rows that pass the filter, in its order (the rows a delete keeps until they are restored or purged).</summary>\n    Task<@Entity@Page> ListDeletedAsync(int limit, @Entity@Position? after, @Entity@Filter filter, CancellationToken cancellationToken);\n\n    /// <summary>How many deleted rows of the current tenant pass the filter.</summary>\n    Task<int> CountDeletedAsync(@Entity@Filter filter, CancellationToken cancellationToken);",
        ["SoftInfra"] = "\n    /// <inheritdoc />\n    public async Task<@Entity@Page> ListDeletedAsync(int limit, @Entity@Position? after, @Entity@Filter filter, CancellationToken cancellationToken)\n    {\n        // Deleted<T>() lifts the soft-delete filter alone: the tenant (and any record access) filter still applies.\n        var items = Filtered(_context.Deleted<@Entity@>().AsNoTracking(), filter);\n        var rows = await @Entity@Order.Properties.Apply(items, filter.SortBy, filter.Ascending, after?.Key, after?.Id ?? default)\n            .Take(limit + 1)\n            .ToListAsync(cancellationToken).ConfigureAwait(false);\n        return new @Entity@Page(rows.Take(limit).ToList(), rows.Count > limit);\n    }\n\n    /// <inheritdoc />\n    public Task<int> CountDeletedAsync(@Entity@Filter filter, CancellationToken cancellationToken) => Filtered(_context.Deleted<@Entity@>(), filter).CountAsync(cancellationToken);",
        // For a store made before lists could be sorted: what entity soft-delete puts into it.
        ["SoftInfraNewestFirst"] = "\n    /// <inheritdoc />\n    public async Task<@Entity@Page> ListDeletedAsync(int limit, @Entity@Position? after, @Entity@Filter filter, CancellationToken cancellationToken)\n    {\n        // Deleted<T>() lifts the soft-delete filter alone: the tenant (and any record access) filter still applies.\n        var items = Filtered(_context.Deleted<@Entity@>().AsNoTracking(), filter);\n        if (after is not null)\n        {\n            var (at, id) = (after.CreatedAt, after.Id);\n            items = items.Where(e => e.CreatedAt < at || (e.CreatedAt == at && e.Id.CompareTo(id) < 0));\n        }\n\n        var rows = await items.OrderByDescending(static e => e.CreatedAt).ThenByDescending(static e => e.Id)\n            .Take(limit + 1)\n            .ToListAsync(cancellationToken).ConfigureAwait(false);\n        return new @Entity@Page(rows.Take(limit).ToList(), rows.Count > limit);\n    }\n\n    /// <inheritdoc />\n    public Task<int> CountDeletedAsync(@Entity@Filter filter, CancellationToken cancellationToken) => Filtered(_context.Deleted<@Entity@>(), filter).CountAsync(cancellationToken);",
        ["SoftService"] = "\n    /// <summary>A page of the deleted rows: what a person who may restore or purge sees (<c>filter[deleted]=true</c>).</summary>\n    public Task<@Entity@Page> ListDeletedAsync(int limit, @Entity@Position? after, @Entity@Filter filter, CancellationToken cancellationToken)\n        => _store.ListDeletedAsync(limit, after, filter, cancellationToken);\n\n    /// <summary>How many deleted rows pass the filter.</summary>\n    public Task<int> CountDeletedAsync(@Entity@Filter filter, CancellationToken cancellationToken) => _store.CountDeletedAsync(filter, cancellationToken);",
        ["SoftMap"] = "\n        // Restore and purge are the kernel's: they find the deleted row through the data layer and commit (404 for a row that is not deleted).\n        endpoints.MapSoftDeleteActions(new SoftDeleteActions<@Entity@Response>\n        {\n            Module = Module,\n            Entity = \"@Entity@\",\n            RecordPath = \"/api/v1/@segment@/{@idparam@}\",\n            OperationPrefix = \"@modulekey@@Plural@\",\n            RestorePermission = \"@Module@.@Plural@.Restore\",\n            PurgePermission = \"@Module@.@Plural@.Purge\",\n            Restore = static async (context, id) => Show(await context.RequestServices.GetRequiredService<SoftDeleteOperations<EolentDbContext>>().RestoreAsync<@Entity@>(ParseId(id), context.RequestAborted).ConfigureAwait(false)),\n            Purge = static (context, id) => context.RequestServices.GetRequiredService<SoftDeleteOperations<EolentDbContext>>().PurgeAsync<@Entity@>(ParseId(id), context.RequestAborted),\n        });",
        ["SoftFake"] = "\n    /// <inheritdoc />\n    public Task<@Entity@Page> ListDeletedAsync(int limit, @Entity@Position? after, @Entity@Filter filter, CancellationToken cancellationToken) => Task.FromResult(new @Entity@Page([], false));\n\n    /// <inheritdoc />\n    public Task<int> CountDeletedAsync(@Entity@Filter filter, CancellationToken cancellationToken) => Task.FromResult(0);",
        ["SoftStoreTest"] = "\n    [Fact]\n    public async Task A_deleted_row_is_hidden_from_the_list_and_listed_as_deleted()\n    {\n        var database = Guid.NewGuid().ToString();\n        await AddAsync(database, TenantA, \"Alpha\", DateTimeOffset.UtcNow);\n        await AddAsync(database, TenantB, \"Beta\", DateTimeOffset.UtcNow);\n        using var scope = AmbientTenantContext.Use(TenantA);\n        await using var context = Create(database);\n        var store = new Ef@Entity@Store(context);\n        var row = Assert.Single(await store.SearchAsync(string.Empty, 10, CancellationToken.None));\n        Assert.Empty((await store.ListDeletedAsync(10, null, new @Entity@Filter(), CancellationToken.None)).Items);\n        store.Remove(row);\n        await context.SaveChangesAsync();\n        // The row is kept, flagged, and the filter of the data layer hides it from everything but the deleted list, which shows the tenant's own deleted rows only.\n        Assert.Empty(await store.SearchAsync(string.Empty, 10, CancellationToken.None));\n        Assert.Null(await store.GetAsync(row.Id, CancellationToken.None));\n        Assert.Equal(0, await store.CountAsync(new @Entity@Filter(), CancellationToken.None));\n        var deleted = Assert.Single((await store.ListDeletedAsync(10, null, new @Entity@Filter(), CancellationToken.None)).Items);\n        Assert.Equal(row.Id, deleted.Id);\n        Assert.True(deleted.IsDeleted);\n        Assert.NotNull(deleted.DeletedAt);\n        Assert.Equal(1, await store.CountDeletedAsync(new @Entity@Filter(), CancellationToken.None));\n    }",
        ["SoftApiTest"] = "\n    [Fact]\n    public async Task A_deleted_@entity@_is_hidden_listed_as_deleted_restored_and_purged()\n    {\n        await using var host = new @Module@ApiHost();\n        var id = await CreateAsync(host, @Module@ApiHost.AdminA, @Module@ApiHost.TenantA);\n        var row = new Uri($\"/api/v1/@segment@/{id}\", UriKind.Relative);\n        using var client = host.Client(@Module@ApiHost.AdminA, @Module@ApiHost.TenantA);\n        string version;\n        using (var read = await client.GetAsync(row))\n        {\n            version = read.Headers.ETag!.Tag;\n        }\n\n        using (var request = new HttpRequestMessage(HttpMethod.Delete, row))\n        {\n            request.Headers.TryAddWithoutValidation(\"If-Match\", version);\n            using var removed = await client.SendAsync(request);\n            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);\n        }\n\n        // Deleted: not found, not listed, and a restore or a purge of a record that is not deleted is 404 too.\n        using (var gone = await client.GetAsync(row))\n        {\n            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);\n        }\n\n        using (var live = await client.GetAsync(new Uri(\"/api/v1/@segment@\", UriKind.Relative)))\n        {\n            Assert.Equal(0, (await @Module@ApiHost.ReadAsync(live)).GetProperty(\"items\").GetArrayLength());\n        }\n\n        using (var deleted = await client.GetAsync(new Uri(\"/api/v1/@segment@?filter[deleted]=true\", UriKind.Relative)))\n        {\n            Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);\n            var item = Assert.Single((await @Module@ApiHost.ReadAsync(deleted)).GetProperty(\"items\").EnumerateArray());\n            Assert.Equal(id, item.GetProperty(\"id\").GetGuid());\n            Assert.NotEqual(System.Text.Json.JsonValueKind.Null, item.GetProperty(\"deletedAt\").ValueKind);\n        }\n\n        using var otherTenant = host.Client(@Module@ApiHost.AdminB, @Module@ApiHost.TenantB);\n        using (var other = await otherTenant.PostAsync(new Uri($\"/api/v1/@segment@/{id}/actions/restore\", UriKind.Relative), null))\n        {\n            Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);\n        }\n\n        using (var restored = await client.PostAsync(new Uri($\"/api/v1/@segment@/{id}/actions/restore\", UriKind.Relative), null))\n        {\n            Assert.Equal(HttpStatusCode.OK, restored.StatusCode);\n        }\n\n        using (var again = await client.PostAsync(new Uri($\"/api/v1/@segment@/{id}/actions/restore\", UriKind.Relative), null))\n        {\n            Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);\n        }\n\n        using (var back = await client.GetAsync(row))\n        {\n            Assert.Equal(HttpStatusCode.OK, back.StatusCode);\n            version = back.Headers.ETag!.Tag;\n        }\n\n        using (var request = new HttpRequestMessage(HttpMethod.Delete, row))\n        {\n            request.Headers.TryAddWithoutValidation(\"If-Match\", version);\n            using var removed = await client.SendAsync(request);\n            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);\n        }\n\n        using (var purged = await client.PostAsync(new Uri($\"/api/v1/@segment@/{id}/actions/purge\", UriKind.Relative), null))\n        {\n            Assert.Equal(HttpStatusCode.NoContent, purged.StatusCode);\n        }\n\n        using (var deleted = await client.GetAsync(new Uri(\"/api/v1/@segment@?filter[deleted]=true\", UriKind.Relative)))\n        {\n            Assert.Equal(0, (await @Module@ApiHost.ReadAsync(deleted)).GetProperty(\"items\").GetArrayLength());\n        }\n\n        // The person without a role may neither list the deleted nor restore or purge.\n        using var nobody = host.Client(@Module@ApiHost.NoRoleA, @Module@ApiHost.TenantA);\n        using (var denied = await nobody.GetAsync(new Uri(\"/api/v1/@segment@?filter[deleted]=true\", UriKind.Relative)))\n        {\n            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);\n        }\n\n        using (var denied = await nobody.PostAsync(new Uri($\"/api/v1/@segment@/{id}/actions/restore\", UriKind.Relative), null))\n        {\n            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);\n        }\n    }",
    };

    // A block between @CreateBegin@ and @CreateEnd@ (or the same for Update) stays unless the entity is made without that operation (--no-create, --no-update): then the markers and what is between them go.
    private static readonly System.Text.RegularExpressions.Regex OperationBlock = new(@"^[ \t]*@(Create|Update|Lookup)Begin@\r?\n(?<body>[\s\S]*?)^[ \t]*@\1End@\r?\n", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // A marker becomes its snippet when the entity has the operation it belongs to: Delete... with --delete, Soft... when that delete keeps the row (the default; --hard-delete removes it).
    private static string Snippet(EntityDefinition entity, string name)
    {
        if (name.StartsWith("Soft", StringComparison.Ordinal) ? !entity.SoftDelete : !entity.Delete)
        {
            return string.Empty;
        }

        var text = DeleteSnippets[name];
        if (entity.SoftDelete && name == "DeleteMap")
        {
            text = text.Replace("\"Delete a @Entity@.\"", "\"Delete a @Entity@: it is hidden and can be restored until the retention period ends.\"", StringComparison.Ordinal);
        }

        return text + "\n";
    }

    /// <summary>The text of one soft-delete snippet for an entity that exists (<c>entity soft-delete</c> puts it into files that are there): the same text the generator writes, starting with a blank line.</summary>
    internal static string SoftSnippetText(string name, string prefix, string module, string entity, string plural, ApiRoute route)
        => Replace(DeleteSnippets[name], prefix, module, new EntityDefinition(entity, plural, [new EntityField("Name", FieldType.String, true, 100, 0, 0)], Delete: true, SoftDelete: true) { Existing = route });

    private static string Replace(string template, string prefix, string module, EntityDefinition entity)
        => Marker.Replace(OperationBlock.Replace(template, block => (block.Groups[1].Value switch { "Create" => entity.Create, "Update" => entity.Update, _ => entity.Lookup }) ? block.Groups["body"].Value : string.Empty), match => Snippet(entity, match.Groups[1].Value))
            .Replace("@Ns@", prefix + "." + module, StringComparison.Ordinal)
            .Replace("@DeletePermission@", entity.DeletePermission, StringComparison.Ordinal)
            .Replace("@Module@", module, StringComparison.Ordinal)
            .Replace("@modulekey@", module.ToLowerInvariant(), StringComparison.Ordinal)
            .Replace("@Plural@", entity.Plural, StringComparison.Ordinal)
            .Replace("@plural@", entity.Plural.ToLowerInvariant(), StringComparison.Ordinal)
            .Replace("@segment@", entity.Route.Segment, StringComparison.Ordinal)
            .Replace("@idparam@", entity.Route.IdParam, StringComparison.Ordinal)
            .Replace("@entity@", entity.Name.ToLowerInvariant(), StringComparison.Ordinal)
            .Replace("@NamedBy@", NamedBy(entity), StringComparison.Ordinal)
            .Replace("@SearchDoc@", SearchDoc(entity), StringComparison.Ordinal)
            .Replace("@Display@", entity.Display?.Name, StringComparison.Ordinal)
            .Replace("@Entity@", entity.Name, StringComparison.Ordinal);

    // ----- What names a row: its text field; without one its key; without a key a short id (the last eight hexadecimal digits of the id: the first ones of a UUID v7 are the time, nearly equal for neighbours).

    private static string NamedBy(EntityDefinition entity)
        => entity.Display is { } text ? "its " + text.Name
        : entity.NameKey is { } key ? "its key, the " + key.Name + " written culture-invariant"
        : "its short id, the last eight hexadecimal digits of its id; a screen puts the label of the entity before it";

    private static string SearchDoc(EntityDefinition entity)
        => entity.Display is { } text ? $"The rows whose {text.Name} contains the text (the case does not matter)"
        : entity.NameKey is { } key ? $"The rows whose {key.Name}, written as text, contains the text"
        : "The newest rows for an empty text, else the rows whose short id contains a text of at least four characters";

    // The name of a row as a text, in C#: what the lookup answers.
    private static string NameText(EntityDefinition entity, string row)
        => entity.Display is { } text ? (text.Required ? $"{row}.{text.Name}" : $"{row}.{text.Name} ?? string.Empty")
        : entity.NameKey is { } key ? $"{row}.{key.Name}.ToString(CultureInfo.InvariantCulture)"
        : $"{row}.Id.ToString(\"N\")[^8..]";

    private static bool NameNeedsCulture(EntityDefinition entity) => entity.Display is null && entity.NameKey is not null;

    private static string Lines(IEnumerable<EntityField> fields, Func<EntityField, string> line, string indent, string separator = "\n")
        => string.Join(separator, fields.Select(f => indent + line(f)));

    private static string DomainFile(EntityDefinition entity)
    {
        var props = Lines(entity.Fields, static f => $"/// <summary>{(f.IsSecret ? $"The protected text of the {f.Wire}; only RecordSecret reads it" : $"The {f.Wire}")}.</summary>\n    public {f.PropertyType} {f.Name} {{ get; set; }}{(f is { IsText: true, Required: true } ? " = string.Empty;" : f is { IsJson: true, Required: true } ? " = JsonField.Parse(\"{}\");" : string.Empty)}\n", "    ", "\n");
        return $$"""
            using System;
            {{(entity.NumberField is null ? string.Empty : "using System.Globalization;\n")}}using Eolent.Kernel.Audit;
            using Eolent.Kernel.Domain;
            {{(entity.NumberField is null ? string.Empty : "using Eolent.Kernel.Numbering;\n")}}{{(entity.Owned is null ? string.Empty : "using Eolent.Kernel.RecordAccess;\n")}}using Eolent.Kernel.Tenants;

            namespace @Ns@.Domain;

            /// <summary>The @Entity@ of the @Module@ module. It is tenant-scoped, so the data layer isolates its rows by tenant, and versioned, so a change must say which version it is based on.</summary>
            public sealed class @Entity@ : ITenantScoped, IVersioned{{(entity.Owned == "person" ? ", IOwnedByPerson" : entity.Owned == "department" ? ", IOwnedByDepartment" : string.Empty)}}{{(entity.SoftDelete ? ", ISoftDeletable" : string.Empty)}}{{(entity.NumberField is null ? string.Empty : ", IRequiresNumber")}}
            {
                /// <summary>The identifier, a UUIDv7 from <c>IIdGenerator</c>.</summary>
                public Guid Id { get; set; }

                /// <summary>The tenant the row belongs to; the data layer stamps it and never lets it change.</summary>
                public Guid TenantId { get; set; }

            {{props.ToString().TrimEnd('\n')}}
            {{NumberMembers(entity)}}
            {{(Loads(entity) ? LegacyIdProperty : string.Empty)}}
                /// <summary>When the row was created.</summary>
                public DateTimeOffset CreatedAt { get; set; }
            {{(entity.SoftDelete ? "\n    /// <summary>Whether the row is deleted: a delete keeps it, hidden, until it is restored or purged (hub ADR 0039). The data layer sets it.</summary>\n    public bool IsDeleted { get; set; }\n\n    /// <summary>When the row was deleted; the data layer sets it.</summary>\n    public DateTimeOffset? DeletedAt { get; set; }\n\n    /// <summary>Who deleted the row (null when the system did); the data layer sets it.</summary>\n    public Guid? DeletedBy { get; set; }\n" : string.Empty)}}
                /// <summary>The concurrency token and the version the API shows; the data layer sets it on every change. Not audited: it changes with every change.</summary>
                [AuditIgnore]
                public string Version { get; set; } = string.Empty;

                /// <summary>Bookkeeping that changes with every change: kept out of the change sets of the audit entries.</summary>
                [AuditIgnore]
                public DateTimeOffset UpdatedAt { get; set; }
            }

            """;
    }

    // The members of a numbered entity (--number): the series it waits for, and the number made of the counter.
    private static string NumberMembers(EntityDefinition entity)
        => entity.NumberField is not { } number ? string.Empty : $$"""

                /// <summary>The series of the {{number.Wire}}, one per tenant.</summary>
                public const string NumberSeries = "@modulekey@.{{entity.Name.ToLowerInvariant()}}";

                /// <inheritdoc />
                public string? NumberSequenceKey => {{number.Name}}.Length == 0 ? NumberSeries : null;

                /// <summary>Makes the {{number.Wire}} of the counter; a prefix or a year is yours to add, before the first record.</summary>
                public void AssignNumber(long counter) => {{number.Name}} = counter.ToString("D6", CultureInfo.InvariantCulture);

            """;

    // The codes of a field of fixed values and its default, next to its length in the create validator.
    private static string ValueConsts(EntityField f)
    {
        if (f.Values is null)
        {
            return string.Empty;
        }

        var codes = string.Join(", ", f.Values.Select(static v => "\"" + v + "\""));
        var text = $"\n    /// <summary>The codes a {f.Wire} takes: a fixed list the code relies on. Renaming or removing one is a change of the code and of the rows (a migration that updates them).</summary>\n    public static readonly IReadOnlyList<string> {f.Name}Values = [{codes}];\n";
        return f.Default is null ? text : text + $"\n    /// <summary>The {f.Wire} of a new row whose create names none.</summary>\n    public const string {f.Name}Default = \"{f.Default}\";\n";
    }

    // ----- Reference fields (ref=Entity): a filter of the list, an index, and a check that the referred row exists in the tenant.

    private static IEnumerable<EntityField> References(EntityDefinition entity) => entity.Fields.Where(static f => f.Reference is not null);

    // The other entities the fields point at: the service asks their lookups. A field that points at the entity itself is checked with its own store (a service cannot take its own lookup).
    private static IEnumerable<string> Targets(EntityDefinition entity) => References(entity).Select(static f => f.Reference!).Where(target => target != entity.Name).Distinct(StringComparer.Ordinal);

    private static string LookupField(string target) => "_" + char.ToLowerInvariant(target[0]) + target[1..] + "Lookup";

    // The fields a list filters by besides the id: the reference fields, the fields of fixed values, the fields asked for with --filterable and, for an owned entity, its owner (a person's
    // ownerUserId, a department's departmentId), so that a screen's Mine choice is a filter of the server.
    internal static IEnumerable<EntityField> FilterFields(EntityDefinition entity)
    {
        var owner = entity.Owned is { } rule ? EntityDefinition.OwnerField(rule).Name : null;
        return References(entity).Concat(entity.Fields.Where(f => f.Reference is null && (f.Name == owner || f.Values is not null || f.Filterable)));
    }

    /// <summary>The fields a list can be sorted by besides <c>createdAt</c>: the field that names a row, the code order of a lookup and the fields asked for with <c>--sortable</c>.</summary>
    internal static IEnumerable<EntityField> SortFields(EntityDefinition entity)
        => entity.Fields.Where(f => f.Sortable || (entity.Lookup && f.Name == "SortOrder") || (f.Name == entity.Display?.Name && EntityDefinition.CanSort(f)));

    private static string FilterType(EntityField f) => f.Type switch
    {
        FieldType.Guid => "Uuid",
        FieldType.Int => "WholeNumber",
        FieldType.Long => "LargeWholeNumber",
        FieldType.Decimal => "Number",
        FieldType.Bool => "Boolean",
        FieldType.Date => "Date",
        FieldType.DateTime => "Timestamp",
        _ => "Text",
    };

    private static bool HasRange(EntityField f) => f.Type is FieldType.Int or FieldType.Long or FieldType.Decimal or FieldType.Date or FieldType.DateTime;

    private static string FilterDocs(EntityDefinition entity)
        => "/// <param name=\"Id\">The ids one of which the row has (the names of many rows are read at once this way), or null.</param>\n"
            + string.Concat(FilterFields(entity).Select(static f => $"/// <param name=\"{f.Name}\">{FilterDoc(f)}</param>\n"))
            + "/// <param name=\"SearchText\">The text of the search (<c>q</c>), a condition like the others, or null.</param>\n"
            + "/// <param name=\"SortBy\">The property the list is sorted by.</param>\n"
            + "/// <param name=\"Ascending\">The direction: by default the newest rows come first.</param>\n";

    private static string FilterDoc(EntityField f)
        => f.Reference is not null ? $"The ids of the {f.Reference} one of which <c>{f.Wire}</c> holds, or null."
        : f.Type == FieldType.Guid ? $"The ids one of which <c>{f.Wire}</c> holds, or null."
        : f.IsText ? $"The texts one of which <c>{f.Wire}</c> is, or null."
        : $"The values and bounds of <c>{f.Wire}</c>, or null.";

    private static string FilterParams(EntityDefinition entity)
        => string.Join(", ", FilterFields(entity)
            .Select(static f => (f.Type == FieldType.Guid ? "IReadOnlyCollection<Guid>?" : f.IsText ? "IReadOnlyCollection<string>?" : $"ValueFilter<{f.Clr}>?") + $" {f.Name} = null")
            .Prepend("IReadOnlyCollection<Guid>? Id = null")
            .Concat(["string? SearchText = null", "string SortBy = \"createdAt\"", "bool Ascending = false"]));

    private static string FilterArgs(EntityDefinition entity)
        => string.Join(", ", FilterFields(entity)
            .Select(static f => f.Type == FieldType.Guid ? $"Ids(request, \"{f.Wire}\")" : f.IsText ? $"request.TextsOf(\"{f.Wire}\")" : $"request.ValuesOf<{f.Clr}>(\"{f.Wire}\")")
            .Prepend("Ids(request, \"id\")")
            .Concat(["request.Search", "sort.Property", "!sort.Descending"]));

    private static string FilterableLine(EntityDefinition entity)
        => "        Filterable = [" + string.Join(", ", FilterFields(entity)
            .Select(static f => $"new ListFilterSpec(\"{f.Wire}\", ListFilterType.{FilterType(f)}{(HasRange(f) ? ", Range: true" : string.Empty)})")
            .Prepend("new ListFilterSpec(\"id\", ListFilterType.Uuid)")
            .Concat(entity.SoftDelete ? ["SoftDeleteEndpoints.DeletedFilter"] : [])) + "],";

    private static string SortableLine(EntityDefinition entity)
        => "        Sortable = [" + string.Join(", ", SortFields(entity).Select(static f => f.Wire).Prepend("createdAt").Select(static name => $"\"{name}\"")) + "],";

    private static string SortProperties(EntityDefinition entity)
        => string.Concat(SortFields(entity).Select(static f => $"\n        .By{(f.Required ? string.Empty : "Optional")}(\"{f.Wire}\", static e => e.{f.Name})"));

    private const string IdsHelper =
        "    // The ids of a filter (filter[id]=a,b, or that of a reference field), or null when it is not given; the parser has already checked that each is a UUID.\n    private static Guid[]? Ids(ListRequest request, string name)\n        => request.Equal.TryGetValue(name, out var values) ? [.. values.Cast<Guid>()] : null;\n";

    private static string FilterWheres(EntityDefinition entity)
        => "        if (filter.Id is { } ids)\n        {\n            var wanted = ids.ToList();\n            items = items.Where(e => wanted.Contains(e.Id));\n        }\n\n" + string.Concat(FilterFields(entity).Select(static f => FilterWhere(f) + "\n"));

    private static string FilterWhere(EntityField f)
    {
        if (f.Type != FieldType.Guid && !f.IsText)
        {
            return $"        items = items.WhereValue(static e => e.{f.Name}, filter.{f.Name});\n";
        }

        var condition = f.Required ? $"wanted.Contains(e.{f.Name})" : f.IsText ? $"e.{f.Name} != null && wanted.Contains(e.{f.Name})" : $"e.{f.Name} != null && wanted.Contains(e.{f.Name}.Value)";
        return $"        if (filter.{f.Name} is {{ }} {f.Wire}Values)\n        {{\n            var wanted = {f.Wire}Values.ToList();\n            items = items.Where(e => {condition});\n        }}\n";
    }

    // The indexes of the sorts (tenant, field, id: a page is read from the index) and of the filters asked for; a reference has its own, and a key its unique index.
    private static string QueryIndexes(EntityDefinition entity)
    {
        var sorted = SortFields(entity).Where(f => f.Name != entity.Display?.Name && !(f.Name == entity.KeyField?.Name && entity.KeyWithin is null))
            .Select(static f => $"            entity.HasIndex(static e => new {{ e.TenantId, e.{f.Name}, e.Id }});");
        var filtered = entity.Fields.Where(f => f.Filterable && f.Reference is null && !SortFields(entity).Any(s => s.Name == f.Name) && f.Name != entity.KeyWithin && f.Name != entity.KeyField?.Name)
            .Select(static f => $"            entity.HasIndex(static e => new {{ e.TenantId, e.{f.Name} }});");
        return string.Join("\n", sorted.Concat(filtered));
    }

    // The index of the field that names a row: the search is ordered by it and, when it can be sorted by, the list.
    private static string DisplayIndex(EntityDefinition entity)
    {
        // The number of --number has its unique index, which serves its order too.
        if (entity.Display is not { } display || display.Numbered || (entity.KeyField == display && entity.KeyWithin is null))
        {
            return string.Empty;
        }

        return display.Sortable || EntityDefinition.CanSort(display) ? "            entity.HasIndex(static e => new { e.TenantId, e.@Display@, e.Id });" : "            entity.HasIndex(static e => new { e.TenantId, e.@Display@ });";
    }

    private static string ReferenceIndexes(EntityDefinition entity)
        => string.Join("\n", References(entity).Where(f => f.Name != entity.KeyWithin).Select(static f => $"            entity.HasIndex(static e => new {{ e.TenantId, e.{f.Name} }});"));

    private static string LookupFields(EntityDefinition entity)
        => string.Concat(Targets(entity).Select(static t => $"    private readonly I{t}Lookup {LookupField(t)};\n"));

    private static string LookupParams(EntityDefinition entity)
        => string.Concat(Targets(entity).Select(static t => $", I{t}Lookup {LookupField(t)[1..]}"));

    private static string LookupAssigns(EntityDefinition entity)
        => string.Join("\n", Targets(entity).Select(static t => $"        ArgumentNullException.ThrowIfNull({LookupField(t)[1..]});\n        {LookupField(t)} = {LookupField(t)[1..]};"));

    // A referred row that the tenant does not have (another tenant's, a deleted one, a made-up id) is refused like a value of the wrong kind: 400 at the field's pointer.
    private static string ReferenceChecks(EntityDefinition entity, string source)
        => string.Join("\n", References(entity).Select(f => $"        if ({source}.{f.Name} is {{ }} {f.Wire} && await {(f.Reference == entity.Name ? "_store" : LookupField(f.Reference!))}.GetAsync({f.Wire}, cancellationToken).ConfigureAwait(false) is null)\n        {{\n            throw new EolentValidationException([ValidationItem.Invalid(\"/{f.Wire}\")]);\n        }}\n"));

    private static string FilterStoreTest(EntityDefinition entity)
    {
        if (References(entity).FirstOrDefault() is not { } f)
        {
            return string.Empty;
        }

        return $$"""

                [Fact]
                public async Task A_filter_of_{{f.Wire}}_keeps_the_rows_that_hold_one_of_its_ids()
                {
                    var database = Guid.NewGuid().ToString();
                    var (first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7());
                    var now = DateTimeOffset.UtcNow;
                    using (AmbientTenantContext.Use(TenantA))
                    {
                        await using var setup = Create(database);
                        foreach (var (name, id) in new[] { ("One", first), ("Two", second), ("Three", second) })
                        {
                            setup.Set<@Entity@>().Add(new @Entity@ { {{RowNamed(entity, "name")}}{{DistinctKey(entity, f)}}, {{f.Name}} = id, CreatedAt = now, UpdatedAt = now });
                        }

                        await setup.SaveChangesAsync();
                    }

                    using var scope = AmbientTenantContext.Use(TenantA);
                    await using var context = Create(database);
                    var store = new Ef@Entity@Store(context);
                    var filter = new @Entity@Filter({{f.Name}}: [second]);
                    Assert.Equal({{Expected(entity, "Three", "Two")}}, (await store.ListAsync(10, null, filter, CancellationToken.None)).Items.Select(static e => e.{{Shown(entity)}}).Order({{Comparer(entity)}}));
                    Assert.Equal(2, await store.CountAsync(filter, CancellationToken.None));
                    Assert.Equal(3, await store.CountAsync(new @Entity@Filter(), CancellationToken.None));
                }

            """;
    }

    private static string FakeLookupArgs(EntityDefinition entity)
        => string.Concat(Targets(entity).Select(static t => $", new Known{t}s()"));

    private static string FakeLookups(EntityDefinition entity)
        => string.Concat(Targets(entity).Select(static t => $$"""

                // The {{t}} rows the tenant has: the ids of the samples, so a valid request refers to a row that exists.
                private sealed class Known{{t}}s : I{{t}}Lookup
                {
                    private static readonly Guid[] Known = [Guid.Parse("11111111-1111-4111-8111-111111111111"), Guid.Parse("22222222-2222-4222-8222-222222222222")];

                    public Task<{{t}}Info?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Known.Contains(id) ? new {{t}}Info(id, "{{t}}") : null);

                    public Task<IReadOnlyList<{{t}}Info>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
                        => Task.FromResult<IReadOnlyList<{{t}}Info>>([.. ids.Where(static id => Known.Contains(id)).Select(static id => new {{t}}Info(id, "{{t}}"))]);

                    public Task<IReadOnlyList<{{t}}Info>> SearchAsync(string text, int limit, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<{{t}}Info>>([]);
                }

            """));

    // A C# string literal of any text: quotes and backslashes escaped, and control characters and line separators as \uXXXX, so a row's name cannot end the literal or the line.
    private static string Literal(string text)
    {
        var literal = new StringBuilder("\"");
        foreach (var c in text)
        {
            _ = c switch
            {
                '"' => literal.Append("\\\""),
                '\\' => literal.Append("\\\\"),
                _ when char.IsControl(c) || c is '\u2028' or '\u2029' or '\u0085' => literal.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}"),
                _ => literal.Append(c),
            };
        }

        return literal.Append('"').ToString();
    }

    private static string SeedFile(EntityDefinition entity)
    {
        var rows = string.Join(", ", (entity.Rows ?? []).Select(static r => $"new({Literal(r.Code)}, {Literal(r.Name)})"));
        return $$"""
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Eolent.Kernel.Identifiers;
            using Eolent.Kernel.Persistence;
            using Eolent.Kernel.Tenants;
            using @Ns@.Domain;

            namespace @Ns@.Application;

            /// <summary>A starting row of the @Plural@: its code and its name.</summary>
            /// <param name="Code">The code.</param>
            /// <param name="Name">The name people see.</param>
            public sealed record @Entity@StartingRow(string Code, string Name);

            /// <summary>
            /// The starting @Plural@ of every tenant (a lookup the tenant manages): the kernel runs it when the host starts, for every tenant there is, and the tenants module for a new tenant. It adds the rows
            /// only while the tenant has no @Plural@ at all, so a tenant that renamed, reordered or removed some keeps its own (one that removed every one gets them back at the next start).
            /// </summary>
            public sealed class @Entity@Seed : ITenantSeed
            {
                /// <summary>The starting rows, in their order (sortOrder 10, 20, 30, ...).</summary>
                public static readonly IReadOnlyList<@Entity@StartingRow> Rows = [{{rows}}];

                private readonly I@Entity@Store _store;
                private readonly IUnitOfWork _unit;
                private readonly IIdGenerator _ids;
                private readonly TimeProvider _time;

                /// <summary>Creates the seed.</summary>
                public @Entity@Seed(I@Entity@Store store, IUnitOfWork unit, IIdGenerator ids, TimeProvider time)
                {
                    ArgumentNullException.ThrowIfNull(store);
                    ArgumentNullException.ThrowIfNull(unit);
                    ArgumentNullException.ThrowIfNull(ids);
                    ArgumentNullException.ThrowIfNull(time);
                    _store = store;
                    _unit = unit;
                    _ids = ids;
                    _time = time;
                }

                /// <inheritdoc />
                public async Task SeedAsync(CancellationToken cancellationToken)
                {
                    if (Rows.Count == 0 || await _store.CountAsync(new @Entity@Filter(), cancellationToken).ConfigureAwait(false) > 0)
                    {
                        return;
                    }

                    var now = _time.GetUtcNow();
                    var order = 0;
                    foreach (var row in Rows)
                    {
                        order += 10;
                        _store.Add(new @Entity@ { Id = _ids.NewId(), Code = row.Code, Name = row.Name, SortOrder = order, CreatedAt = now, UpdatedAt = now });
                    }

                    try
                    {
                        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (UniqueViolationException)
                    {
                        // Another run seeded the tenant at the same time (two instances starting, or a start and the tenant's event): its rows are there, which is what this run wanted.
                    }
                }
            }

            """;
    }

    private static string SecretsFile(EntityDefinition entity)
    {
        var columns = string.Join("\n\n", entity.Secrets.Select(static f => $"    /// <summary>The column of the {f.Wire}.</summary>\n    public static readonly SecretColumn {f.Name} = new(\"@modulekey@\", \"@Entity@\", \"{f.Name}\", \"@modulekey@_@plural@\", \"Id\", true);"));
        return $$"""
            using Eolent.Kernel.Settings;

            namespace @Ns@.Application;

            /// <summary>The secret columns of the @Entity@ (hub spec/settings.md section 2a): written and never read back by the API, protected under the purpose of their row.</summary>
            public static class @Entity@Secrets
            {
            {{columns}}
            }

            """;
    }

    private static string DecimalMax(EntityField f) => "1" + new string('0', f.Precision - f.Scale) + "m";

    private static string RulesFile(EntityDefinition entity)
    {
        // A server field is written only by the module: it is in neither request, nor in their rules (its length and values are still constants, which the model and the module use).
        var client = entity.ClientFields;
        var createParams = string.Join(", ", client.Select(static f => $"{f.CreateType} {f.Name}"));
        var paramDocs = Lines(client, static f => $"/// <param name=\"{f.Name}\">The {f.Wire}.</param>", string.Empty);
        var changeProps = Lines(client, static f => $"/// <summary>The new {f.Wire}, or null to leave it alone (to clear it, send null: it is then in <see cref=\"Cleared\"/>).</summary>\n    public {f.ChangeType} {f.Name} {{ get; init; }}\n", "    ");
        var consts = Lines(entity.Fields.Where(static f => f.Type == FieldType.String), static f => $"/// <summary>The longest {f.Wire}.</summary>\n    public const int {f.Name}Length = {f.Length.ToString(CultureInfo.InvariantCulture)};\n{ValueConsts(f)}", "    ")
            + (entity.Fields.Any(static f => f.Type == FieldType.Decimal) ? "\n" : string.Empty) + Lines(entity.Fields.Where(static f => f.Type == FieldType.Decimal), static f => $"/// <summary>The decimal {f.Wire} is below this (the column has {f.Precision.ToString(CultureInfo.InvariantCulture)} digits, {f.Scale.ToString(CultureInfo.InvariantCulture)} after the point).</summary>\n    public const decimal {f.Name}Max = {DecimalMax(f)};\n", "    ");
        consts += Lines(entity.Fields.Where(static f => f.IsJson), static f => $"/// <summary>The longest {f.Wire}, written without white space.</summary>\n    public const int {f.Name}Length = {f.Length.ToString(CultureInfo.InvariantCulture)};\n", "    ");
        consts += Lines(entity.Secrets, static f => $"/// <summary>The longest {f.Wire}.</summary>\n    public const int {f.Name}Length = 4000;\n", "    ");
        var create = new StringBuilder();
        var update = new StringBuilder();
        foreach (var f in client)
        {
            switch (f.Type)
            {
                case FieldType.String when f.Values is not null:
                    // A fixed list the code relies on: any other code is Eolent.Validation.Invalid at the field's pointer. A missing value takes the default on create (the service), or is required.
                    if (f.Required && f.Default is null)
                    {
                        create.Append(CultureInfo.InvariantCulture, $"        RuleFor(static e => e.{f.Name}).NotEmpty();\n");
                    }

                    // An empty text is a missing value only where NotEmpty already says so; elsewhere it is not one of the codes.
                    create.Append(CultureInfo.InvariantCulture, $"        RuleFor(static e => e.{f.Name}).Must(static v => {(f.Required && f.Default is null ? "string.IsNullOrEmpty(v)" : "v is null")} || {f.Name}Values.Contains(v));\n");
                    update.Append(CultureInfo.InvariantCulture, $"        When(static e => e.{f.Name} is not null, () => RuleFor(static e => e.{f.Name}!).Must(static v => Create@Entity@Validator.{f.Name}Values.Contains(v)));\n");
                    break;
                case FieldType.Secret:
                    // An empty text is never a secret: a required one must be there, an optional one that is given must not be empty.
                    create.Append(f.Required
                        ? $"        RuleFor(static e => e.{f.Name}).NotEmpty().MaximumLength({f.Name}Length);\n"
                        : $"        When(static e => e.{f.Name} is not null, () => RuleFor(static e => e.{f.Name}!).NotEmpty().MaximumLength({f.Name}Length));\n");
                    update.Append(CultureInfo.InvariantCulture, $"        When(static e => e.{f.Name} is not null, () => RuleFor(static e => e.{f.Name}!).NotEmpty().MaximumLength(Create@Entity@Validator.{f.Name}Length));\n");
                    break;
                case FieldType.String:
                    create.Append(CultureInfo.InvariantCulture, $"        RuleFor(static e => e.{f.Name}){(f.Required ? ".NotEmpty()" : string.Empty)}.MaximumLength({f.Name}Length);\n");
                    update.Append(f.Required
                        ? $"        When(static e => e.{f.Name} is not null, () => RuleFor(static e => e.{f.Name}!).NotEmpty().MaximumLength(Create@Entity@Validator.{f.Name}Length));\n"
                        : $"        RuleFor(static e => e.{f.Name}).MaximumLength(Create@Entity@Validator.{f.Name}Length);\n");
                    break;
                case FieldType.Json:
                    // An object, nested at most 32 deep and without U+0000, no longer than the field (spec/api-conventions.md section 4).
                    if (f.Required)
                    {
                        create.Append(CultureInfo.InvariantCulture, $"        RuleFor(static e => e.{f.Name}).NotNull();\n");
                    }

                    foreach (var (rules, limit) in new[] { (create, $"{f.Name}Length"), (update, $"Create@Entity@Validator.{f.Name}Length") })
                    {
                        rules.Append(CultureInfo.InvariantCulture, $"        RuleFor(static e => e.{f.Name}).Must(static v => v is null || v.IsAcceptable).WithErrorCode(\"Eolent.Validation.Invalid\");\n");
                        rules.Append(CultureInfo.InvariantCulture, $"        RuleFor(static e => e.{f.Name}).Must(static v => v is null || v.Text.Length <= {limit}).WithErrorCode(\"Eolent.Validation.TooLong\");\n");
                    }

                    break;
                case FieldType.Decimal:
                    create.Append(CultureInfo.InvariantCulture, $"        RuleFor(static e => e.{f.Name}){(f.Required ? ".NotNull()" : string.Empty)}.Must(static v => v is null || Math.Abs(v.Value) < {f.Name}Max);\n");
                    update.Append(CultureInfo.InvariantCulture, $"        RuleFor(static e => e.{f.Name}).Must(static v => v is null || Math.Abs(v.Value) < Create@Entity@Validator.{f.Name}Max);\n");

                    // A column keeps only its scale: more decimals would be rounded on the way in, and the answer would show a value that is not stored.
                    foreach (var rules in new[] { create, update })
                    {
                        rules.Append(CultureInfo.InvariantCulture, $"        RuleFor(static e => e.{f.Name}).Must(static v => v is null || decimal.Round(v.Value, {f.Scale.ToString(CultureInfo.InvariantCulture)}) == v.Value);\n");
                    }

                    break;
                case FieldType.Guid when f.Required:
                    create.Append(CultureInfo.InvariantCulture, $"        RuleFor(static e => e.{f.Name}).NotNull().NotEqual(Guid.Empty);\n");
                    update.Append(CultureInfo.InvariantCulture, $"        RuleFor(static e => e.{f.Name}).NotEqual(Guid.Empty);\n");
                    break;
                default:
                    if (f.Required)
                    {
                        create.Append(CultureInfo.InvariantCulture, $"        RuleFor(static e => e.{f.Name}).NotNull();\n");
                    }

                    break;
            }
        }

        // System is needed for Math (decimal), Guid, DateOnly and DateTimeOffset; with only text, whole numbers and booleans the directive would be unused, which the analyzers refuse.
        var system = client.Any(static f => f.Type is FieldType.Decimal or FieldType.Guid or FieldType.Date or FieldType.DateTime) ? "using System;\n" : string.Empty;
        if (entity.Fields.Any(static f => f.Values is not null))
        {
            system += "using System.Collections.Generic;\n";
        }

        if (client.Any(static f => f.Values is not null))
        {
            system += "using System.Linq;\n";
        }

        if (client.Any(static f => f.IsJson))
        {
            system += "using Eolent.Kernel.Domain;\n";
        }

        return $$"""
            {{system}}using FluentValidation;

            namespace @Ns@.Application;

            /// <summary>What a client sends to create one @Entity@.</summary>
            {{paramDocs.TrimEnd('\n')}}
            public sealed record Create@Entity@({{createParams}}){{(entity.Secrets.Count == 0 ? ";" : "\n{\n    /// <summary>Only the name of the type: a record would print its values, and one of them is a secret.</summary>\n    public override string ToString() => nameof(Create@Entity@);\n}")}}

            /// <summary>What a client sends to change one @Entity@: a JSON Merge Patch, so an absent property is left alone.</summary>
            public sealed class Update@Entity@
            {
            {{changeProps.TrimEnd('\n')}}

                /// <summary>The wire names of the properties that were sent as null: they clear an optional field.</summary>
                [System.Text.Json.Serialization.JsonIgnore]
                public System.Collections.Generic.IReadOnlySet<string> Cleared { get; init; } = new System.Collections.Generic.HashSet<string>();
            }

            /// <summary>The rules of a new @Entity@. They live here, in one place, and the bridge turns a failure into the validation error of the error format.</summary>
            public sealed class Create@Entity@Validator : AbstractValidator<Create@Entity@>
            {
            {{consts.TrimEnd('\n')}}

                /// <summary>Creates the validator.</summary>
                public Create@Entity@Validator()
                {
            {{create.ToString().TrimEnd('\n')}}
                }
            }

            /// <summary>The same rules for a change.</summary>
            public sealed class Update@Entity@Validator : AbstractValidator<Update@Entity@>
            {
                /// <summary>Creates the validator.</summary>
                public Update@Entity@Validator()
                {
            {{update.ToString().TrimEnd('\n')}}
                }
            }

            """;
    }

    private static string StoreInterfaceFile(EntityDefinition entity) => $$"""
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Eolent.Kernel.Persistence;
        using @Ns@.Domain;

        namespace @Ns@.Application;

        /// <summary>The position after which the next page starts: the last item of the previous page.</summary>
        /// <param name="Key">The value of the property the list is sorted by in that item, as <see cref="ListOrder{T}.KeyOf"/> writes it.</param>
        /// <param name="Id">Its identifier, which breaks ties between items of the same value.</param>
        public sealed record @Entity@Position(string Key, Guid Id);

        /// <summary>The properties the list can be sorted by (<c>sort</c>).</summary>
        public static class @Entity@Order
        {
            /// <summary>The orders of the list; a property that is added here goes into the list operation too.</summary>
            public static ListOrder<@Entity@> Properties { get; } = new ListOrder<@Entity@>(static e => e.Id)
                .By("createdAt", static e => e.CreatedAt){{SortProperties(entity)}};
        }

        /// <summary>What a list is asked for: the ids one of which the row must have (<c>filter[id]</c>), the values of the fields that can be filtered by, the text of the search and the order; null is no condition.</summary>
        {{FilterDocs(entity)}}public sealed record @Entity@Filter({{FilterParams(entity)}});

        /// <summary>A page of a list, in the order asked for.</summary>
        /// <param name="Items">The items of the page, at most the limit.</param>
        /// <param name="HasMore">Whether more items follow the last one.</param>
        public sealed record @Entity@Page(IReadOnlyList<@Entity@> Items, bool HasMore);

        /// <summary>The persistence the use cases need. The Infrastructure layer implements it; the application layer knows nothing of the database.</summary>
        public interface I@Entity@Store
        {
            /// <summary>One tracked @Entity@ of the current tenant, or null.</summary>
            Task<@Entity@?> GetAsync(Guid id, CancellationToken cancellationToken);

            /// <summary>The rows with these ids.</summary>
            Task<IReadOnlyList<@Entity@>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

            /// <summary>@SearchDoc@, at most <paramref name="limit"/>.</summary>
            Task<IReadOnlyList<@Entity@>> SearchAsync(string text, int limit, CancellationToken cancellationToken);

            /// <summary>A page of the current tenant's rows that pass the filter, in its order, after <paramref name="after"/> when given.</summary>
            Task<@Entity@Page> ListAsync(int limit, @Entity@Position? after, @Entity@Filter filter, CancellationToken cancellationToken);
        @LookupBegin@

            /// <summary>Whether a row of the current tenant other than <paramref name="except"/> has the code.</summary>
            Task<bool> CodeTakenAsync(string code, Guid? except, CancellationToken cancellationToken);
        @LookupEnd@

            /// <summary>How many rows of the current tenant pass the filter: the total of a list that was asked for it.</summary>
            Task<int> CountAsync(@Entity@Filter filter, CancellationToken cancellationToken);

            /// <summary>Starts tracking a new row; the unit of work saves it.</summary>
            void Add(@Entity@ entity);
        {{KeyStoreMembers(entity).TrimEnd('\n')}}
        @DeleteStore@
        @SoftStore@
        }

        """;

    private static string PlainCreate(EntityDefinition entity, string commit, string assign) => $$"""
                /// <summary>Creates a @Entity@.</summary>
                public async Task<@Entity@> CreateAsync(Create@Entity@ request, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(request);
                    new Create@Entity@Validator().Validate(request).ThrowIfInvalid();
            {{ReferenceChecks(entity, "request")}}
            @LookupBegin@
                    await RefuseTakenCodeAsync(request.Code, null, cancellationToken).ConfigureAwait(false);
            @LookupEnd@
            {{(entity.Owned == "department" ? "        var departmentId = await RecordOwnership.ChooseDepartmentAsync(_departments, \"@modulekey@.@Entity@\", request.DepartmentId, cancellationToken).ConfigureAwait(false);\n" : string.Empty)}}
                    var now = _time.GetUtcNow();
            {{(entity.Secrets.Count > 0 ? "        var id = _ids.NewId();\n" : string.Empty)}}        var entity = new @Entity@ { Id = {{(entity.Secrets.Count > 0 ? "id" : "_ids.NewId()")}}, {{assign}}, CreatedAt = now, UpdatedAt = now };
            {{(entity.NumberField is null ? string.Empty : "        await _sequences.EnsureAsync(@Entity@.NumberSeries, 1, cancellationToken).ConfigureAwait(false);\n")}}        _store.Add(entity);
                    await {{commit}}(cancellationToken).ConfigureAwait(false);
                    return entity;
                }
            """;

    private static string ServiceFile(EntityDefinition entity)
    {
        // A server field starts at its default (values=...:default=...) or at the type's; the module writes it afterwards.
        var assign = string.Join(", ", entity.Fields.Where(static f => f.Client || f.Default is not null).Select(static f => f.Server
            ? $"{f.Name} = Create@Entity@Validator.{f.Name}Default"
            : $"{f.Name} = {Given(f, "id")}"));
        if (entity.Owned == "department")
        {
            assign = assign.Replace("DepartmentId = request.DepartmentId", "DepartmentId = departmentId", StringComparison.Ordinal);
        }

        var requiredClears = Lines(entity.ClientFields.Where(static f => f.Required), static f => $"if (change.Cleared.Contains(\"{f.Wire}\"))\n        {{\n            throw new EolentValidationException([ValidationItem.Required(\"/{f.Wire}\")]);\n        }}\n", "        ");
        var changes = new StringBuilder();
        foreach (var f in entity.ClientFields)
        {
            var value = f.IsValue && f.Required ? $"change.{f.Name}.Value"
                : f.IsSecret ? $"_secrets.Protect(@Entity@Secrets.{f.Name}, entity.Id, change.{f.Name})"
                : $"change.{f.Name}";
            changes.Append(CultureInfo.InvariantCulture, $"        if (change.{f.Name} is not null)\n        {{\n            entity.{f.Name} = {value};\n            changed = true;\n        }}\n\n");
            if (!f.Required)
            {
                changes.Append(CultureInfo.InvariantCulture, $"        if (change.Cleared.Contains(\"{f.Wire}\"))\n        {{\n            entity.{f.Name} = null;\n            changed = true;\n        }}\n\n");
            }
        }

        var info = NameText(entity, "entity");
        var commit = entity.Lookup ? "CommitCodeAsync" : "_unit.CommitAsync";
        return $$"""
            using System;
            using System.Collections.Generic;
            {{(NameNeedsCulture(entity) ? "using System.Globalization;\n" : string.Empty)}}using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using Eolent.Kernel.Errors;
            using Eolent.Kernel.Identifiers;
            {{(Loads(entity) ? "using Eolent.Kernel.Loading;\n" : string.Empty)}}{{(entity.NumberField is null ? string.Empty : "using Eolent.Kernel.Numbering;\n")}}using Eolent.Kernel.Persistence;
            {{(entity.Owned == "department" ? "using Eolent.Kernel.RecordAccess;\n" : string.Empty)}}{{(entity.Secrets.Count > 0 ? "using Eolent.Kernel.Settings;\n" : string.Empty)}}using Eolent.Kernel.Validation;
            using @Ns@.Contracts;
            using @Ns@.Domain;

            namespace @Ns@.Application;

            /// <summary>The use cases of @Entity@. A use case validates, changes the entity and commits through the unit of work; the Api layer only translates HTTP.</summary>
            public sealed class @Entity@Service : I@Entity@Lookup
            {
                private readonly I@Entity@Store _store;
                private readonly IUnitOfWork _unit;
                private readonly IIdGenerator _ids;
                private readonly TimeProvider _time;
            {{(entity.Secrets.Count > 0 ? "    private readonly RecordSecret _secrets;\n" : string.Empty)}}{{(entity.Owned == "department" ? "    private readonly IDepartmentMembership _departments;\n" : string.Empty)}}{{(entity.NumberField is null ? string.Empty : "    private readonly ISequenceAdmin _sequences;\n")}}{{LookupFields(entity)}}
                /// <summary>Creates the service.</summary>
                public @Entity@Service(I@Entity@Store store, IUnitOfWork unit, IIdGenerator ids, TimeProvider time{{LookupParams(entity)}}{{(entity.Secrets.Count > 0 ? ", RecordSecret secrets" : string.Empty)}}{{(entity.Owned == "department" ? ", IDepartmentMembership departments" : string.Empty)}}{{(entity.NumberField is null ? string.Empty : ", ISequenceAdmin sequences")}})
                {
                    ArgumentNullException.ThrowIfNull(store);
                    ArgumentNullException.ThrowIfNull(unit);
                    ArgumentNullException.ThrowIfNull(ids);
                    ArgumentNullException.ThrowIfNull(time);
                    _store = store;
                    _unit = unit;
                    _ids = ids;
                    _time = time;
            {{(entity.Secrets.Count > 0 ? "        ArgumentNullException.ThrowIfNull(secrets);\n        _secrets = secrets;\n" : string.Empty)}}{{(entity.Owned == "department" ? "        ArgumentNullException.ThrowIfNull(departments);\n        _departments = departments;\n" : string.Empty)}}{{(entity.NumberField is null ? string.Empty : "        ArgumentNullException.ThrowIfNull(sequences);\n        _sequences = sequences;\n")}}{{LookupAssigns(entity)}}
                }

            {{(Loads(entity) ? LoadMethods(entity, assign, commit) : PlainCreate(entity, commit, assign))}}

                /// <summary>One @Entity@ of the current tenant; <see cref="EolentException.NotFound"/> when there is none (an id of another tenant is the same 404).</summary>
                public async Task<@Entity@> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
                    => await _store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

                /// <summary>Applies a change to a loaded @Entity@ and saves it. The caller has already checked the precondition of the version.</summary>
                public async Task UpdateAsync(@Entity@ entity, Update@Entity@ change, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(entity);
                    ArgumentNullException.ThrowIfNull(change);
                    new Update@Entity@Validator().Validate(change).ThrowIfInvalid();
            {{ReferenceChecks(entity, "change")}}
            @LookupBegin@
                    if (change.Code is { } code && code != entity.Code)
                    {
                        await RefuseTakenCodeAsync(code, entity.Id, cancellationToken).ConfigureAwait(false);
                    }

            @LookupEnd@
            {{(entity.Owned == "department" ? "        if (change.Cleared.Contains(\"departmentId\"))\n        {\n            throw new EolentValidationException([ValidationItem.Required(\"/departmentId\")]);\n        }\n\n        if (change.DepartmentId is { } given && given != entity.DepartmentId)\n        {\n            await RecordOwnership.CheckGiveAwayAsync(_departments, \"@modulekey@.@Entity@\", given, cancellationToken).ConfigureAwait(false);\n        }\n" : string.Empty)}}
            {{requiredClears.TrimEnd('\n')}}
                    var changed = false;
            {{changes.ToString().TrimEnd('\n')}}

                    if (changed)
                    {
            {{(Loads(entity) ? "            Judge(entity, null);\n" : string.Empty)}}            entity.UpdatedAt = _time.GetUtcNow();
                    }

                    await {{commit}}(cancellationToken).ConfigureAwait(false);
                }
            @LookupBegin@

                // A code is unique in the tenant: one that another row has is refused at its field, and a race the unique index decides is the same refusal.
                private async Task RefuseTakenCodeAsync(string code, Guid? except, CancellationToken cancellationToken)
                {
                    if (await _store.CodeTakenAsync(code, except, cancellationToken).ConfigureAwait(false))
                    {
                        throw new EolentValidationException([ValidationItem.Invalid("/code")]);
                    }
                }

                private async Task CommitCodeAsync(CancellationToken cancellationToken)
                {
                    try
                    {
                        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (UniqueViolationException)
                    {
                        throw new EolentValidationException([ValidationItem.Invalid("/code")]);
                    }
                }
            @LookupEnd@
            @DeleteService@
            @SoftService@

                /// <summary>How many rows of the current tenant pass the filter.</summary>
                public Task<int> CountAsync(@Entity@Filter filter, CancellationToken cancellationToken) => _store.CountAsync(filter, cancellationToken);

                /// <summary>A page of the list.</summary>
                public Task<@Entity@Page> ListAsync(int limit, @Entity@Position? after, @Entity@Filter filter, CancellationToken cancellationToken)
                    => _store.ListAsync(limit, after, filter, cancellationToken);

                /// <inheritdoc />
                public async Task<@Entity@Info?> GetAsync(Guid id, CancellationToken cancellationToken)
                {
                    var entity = await _store.GetAsync(id, cancellationToken).ConfigureAwait(false);
                    return entity is null ? null : Info(entity);
                }

                /// <inheritdoc />
                public async Task<IReadOnlyList<@Entity@Info>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(ids);
                    ArgumentOutOfRangeException.ThrowIfGreaterThan(ids.Count, I@Entity@Lookup.MaxItems);
                    var found = await _store.GetManyAsync(ids, cancellationToken).ConfigureAwait(false);
                    return [.. found.Select(Info)];
                }

                /// <inheritdoc />
                public async Task<IReadOnlyList<@Entity@Info>> SearchAsync(string text, int limit, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(text);
                    ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
                    ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, I@Entity@Lookup.MaxItems);
                    var found = await _store.SearchAsync(text, limit, cancellationToken).ConfigureAwait(false);
                    return [.. found.Select(Info)];
                }

                private static @Entity@Info Info(@Entity@ entity) => new(entity.Id, {{info}});
            }

            """;
    }

    private const string LookupFile = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;

        namespace @Ns@.Contracts;

        /// <summary>What another module learns about a @Entity@: the facts it may keep a copy of in an issued document (ADR 0009, rule 4).</summary>
        /// <param name="Id">The identifier.</param>
        /// <param name="Name">What names the row (@NamedBy@).</param>
        public sealed record @Entity@Info(Guid Id, string Name);

        /// <summary>
        /// The lookups other modules use instead of reading this module's tables (ADR 0009, rule 2): get by id, get many by ids, search. A module that stores an id of this module declares it under
        /// <c>dependencies</c> in its manifest. The lookup returns only what the current tenant owns.
        /// </summary>
        public interface I@Entity@Lookup
        {
            /// <summary>The most ids <see cref="GetManyAsync"/> accepts and the most items <see cref="SearchAsync"/> returns: a larger request is refused, so no caller hands the database an unbounded query.</summary>
            public const int MaxItems = 200;

            /// <summary>One row by id, or null when the current tenant has none.</summary>
            Task<@Entity@Info?> GetAsync(Guid id, CancellationToken cancellationToken);

            /// <summary>The rows with these ids (at most <see cref="MaxItems"/> ids); an id the current tenant does not own is left out.</summary>
            Task<IReadOnlyList<@Entity@Info>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

            /// <summary>@SearchDoc@, at most <paramref name="limit"/> (1 to <see cref="MaxItems"/>).</summary>
            Task<IReadOnlyList<@Entity@Info>> SearchAsync(string text, int limit, CancellationToken cancellationToken);
        }

        """;

    private static string InfrastructureFile(EntityDefinition entity)
    {
        var props = new StringBuilder();
        foreach (var f in entity.Fields)
        {
            props.Append(CultureInfo.InvariantCulture, $"            entity.Property(static e => e.{f.Name})");
            if (f.Type == FieldType.String)
            {
                props.Append(CultureInfo.InvariantCulture, $".HasMaxLength(Create@Entity@Validator.{f.Name}Length)");
            }

            if (f.Type == FieldType.Decimal)
            {
                props.Append(CultureInfo.InvariantCulture, $".HasPrecision({f.Precision.ToString(CultureInfo.InvariantCulture)}, {f.Scale.ToString(CultureInfo.InvariantCulture)})");
            }

            if (f.Required && f.IsText)
            {
                props.Append(".IsRequired()");
            }

            props.Append(";\n");
        }

        if (Loads(entity))
        {
            props.Append(LegacyIdModel);
        }

        var search = SearchMethod(entity);
        return $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using Eolent.Kernel.Data;{{(FilterFields(entity).Any(static f => f.Type != FieldType.Guid && !f.IsText) ? "\nusing Eolent.Kernel.Persistence;" : string.Empty)}}
            using @Ns@.Application;
            using @Ns@.Domain;
            using Microsoft.EntityFrameworkCore;

            namespace @Ns@.Infrastructure;

            /// <summary>The table of the @Entity@. The application's migrations create it from the combined model (modules ship no migrations).</summary>
            public sealed class @Entity@Model : IModuleModel
            {
                /// <inheritdoc />
                public void Configure(ModelBuilder modelBuilder)
                {
                    ArgumentNullException.ThrowIfNull(modelBuilder);
                    modelBuilder.Entity<@Entity@>(entity =>
                    {
                        entity.ToTable("@modulekey@_@plural@");
                        entity.HasKey(static e => e.Id);
                        entity.Property(static e => e.Id).ValueGeneratedNever();
            {{props.ToString().TrimEnd('\n')}}
            {{DisplayIndex(entity)}}
                        entity.HasIndex(static e => new { e.TenantId, e.CreatedAt, e.Id });
            {{(entity.SoftDelete ? "            entity.HasIndex(static e => new { e.TenantId, e.IsDeleted });" : string.Empty)}}
            {{ReferenceIndexes(entity)}}
            {{QueryIndexes(entity)}}
            {{KeyIndex(entity)}}
            {{(entity.NumberField is null ? string.Empty : $"            entity.HasIndex(static e => new {{ e.TenantId, e.{entity.NumberField.Name} }}).IsUnique();")}}
                        @LookupBegin@
                        entity.HasIndex(static e => new { e.TenantId, e.Code }).IsUnique();
                        @LookupEnd@
                    });
                }
            }

            /// <summary>Reads and adds rows through the application's context: the tenant filter of the data layer decides what exists.</summary>
            public sealed class Ef@Entity@Store : I@Entity@Store
            {
                private readonly EolentDbContext _context;

                /// <summary>Creates the store; it lives as long as the request.</summary>
                public Ef@Entity@Store(EolentDbContext context)
                {
                    ArgumentNullException.ThrowIfNull(context);
                    _context = context;
                }

                /// <inheritdoc />
                public Task<@Entity@?> GetAsync(Guid id, CancellationToken cancellationToken)
                    => _context.Set<@Entity@>().SingleOrDefaultAsync(e => e.Id == id, cancellationToken);

                /// <inheritdoc />
                public async Task<IReadOnlyList<@Entity@>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(ids);
                    var wanted = ids.ToList();
                    return await _context.Set<@Entity@>().AsNoTracking().Where(e => wanted.Contains(e.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
                }

            {{search}}
                /// <inheritdoc />
                public async Task<@Entity@Page> ListAsync(int limit, @Entity@Position? after, @Entity@Filter filter, CancellationToken cancellationToken)
                {
                    // Keyset paging: stable under inserts, no offset to skip. The id breaks ties between items of the same value.
                    var items = Filtered(_context.Set<@Entity@>().AsNoTracking(), filter);
                    var rows = await @Entity@Order.Properties.Apply(items, filter.SortBy, filter.Ascending, after?.Key, after?.Id ?? default)
                        .Take(limit + 1)
                        .ToListAsync(cancellationToken).ConfigureAwait(false);
                    return new @Entity@Page(rows.Take(limit).ToList(), rows.Count > limit);
                }

            @LookupBegin@
                /// <inheritdoc />
                public Task<bool> CodeTakenAsync(string code, Guid? except, CancellationToken cancellationToken)
                    => except is { } id
                        ? _context.Set<@Entity@>().AnyAsync(e => e.Code == code && e.Id != id, cancellationToken)
                        : _context.Set<@Entity@>().AnyAsync(e => e.Code == code, cancellationToken);

            @LookupEnd@
                /// <inheritdoc />
                public Task<int> CountAsync(@Entity@Filter filter, CancellationToken cancellationToken) => Filtered(_context.Set<@Entity@>(), filter).CountAsync(cancellationToken);

                // What the list and its total are of: every condition of the filter, the search among them.
                private static IQueryable<@Entity@> Filtered(IQueryable<@Entity@> items, @Entity@Filter filter)
                {
                    ArgumentNullException.ThrowIfNull(filter);
            {{FilterWheres(entity)}}
                    return filter.SearchText is { } text ? Matching(items, text) : items;
                }

                /// <inheritdoc />
                public void Add(@Entity@ entity)
                {
                    ArgumentNullException.ThrowIfNull(entity);
                    _context.Set<@Entity@>().Add(entity);
                }
            {{KeyInfrastructureMembers(entity).TrimEnd('\n')}}
            @DeleteInfra@
            @SoftInfra@
            }

            """;
    }

    // The search of the store, as members of the class (their lines are indented like the members around them): the condition, which the list uses too, and the search of the lookup.
    private static string SearchMethod(EntityDefinition entity)
    {
        const string Head = """
                /// <inheritdoc />
                public async Task<IReadOnlyList<@Entity@>> SearchAsync(string text, int limit, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(text);
            """;
        const string Condition = """
                // The condition of the search: of the lookup's search and of the list's q.
                private static IQueryable<@Entity@> Matching(IQueryable<@Entity@> items, string text)
                {
            """;
        if ((entity.Display ?? entity.NameKey) is not { } named)
        {
            return Head + """

                        var items = Matching(_context.Set<@Entity@>().AsNoTracking(), text);
                        return await items.OrderByDescending(static e => e.CreatedAt).ThenByDescending(static e => e.Id)
                            .Take(limit)
                            .ToListAsync(cancellationToken).ConfigureAwait(false);
                    }


                """ + Condition + """

                        // The short id is the end of the id written as text (36 characters, so it starts at 28). No column and no index hold it: the tenant's rows are scanned.
                        var needle = text.ToLowerInvariant();
                        if (needle.Length is > 0 and < 4)
                        {
                            return items.Where(static e => false);
                        }

                        // EF Core translates neither a culture nor a range: ToString() and ToLower() become the text of the id in lower case on both databases.
                #pragma warning disable CA1304, CA1305, CA1311, CA1862, IDE0057
                        return needle.Length > 0 ? items.Where(e => e.Id.ToString().ToLower().Substring(28).Contains(needle)) : items;
                #pragma warning restore CA1304, CA1305, CA1311, CA1862, IDE0057
                    }

                """;
        }

        var text = entity.Display is not null;
        var condition = !text ? $"e.{named.Name}.ToString().ToLower().Contains(needle)"
            : named.Required ? "e.@Display@.ToLower().Contains(needle)" : "e.@Display@ != null && e.@Display@.ToLower().Contains(needle)";
        var comment = text
            ? "        // Lower case on both sides: typing \"tick\" finds \"Ticket 1\" (a plain Contains is case-sensitive on PostgreSQL).\n"
            : "        // The key is searched as the database writes it as text (no culture); no index serves this: the tenant's rows are scanned.\n";
        var why = text
            ? "        // The analyzers ask for a culture and for a StringComparison overload of Contains. EF Core translates neither, and the Npgsql provider does not translate ToLowerInvariant either; ToLower() becomes lower() on both sides. Test on PostgreSQL before removing this pragma.\n"
            : "        // The analyzers ask for a culture. EF Core does not translate one: ToString() and ToLower() become the key as text in lower case on both databases.\n";
        var codes = text ? "CA1304, CA1311, CA1862" : "CA1304, CA1305, CA1311, CA1862";
        return Head + "\n" + $$"""
                    return await Matching(_context.Set<@Entity@>().AsNoTracking(), text)
                        .OrderBy(static e => e.{{named.Name}}).ThenBy(static e => e.Id)
                        .Take(limit)
                        .ToListAsync(cancellationToken).ConfigureAwait(false);
                }


            """ + Condition + "\n" + comment + "        var needle = text.ToLowerInvariant();\n" + why + $"#pragma warning disable {codes}\n        return items.Where(e => {condition});\n#pragma warning restore {codes}\n    }}\n";
    }

    // The value of a JSON field replaces the stored one (spec/api-conventions.md section 4); what is no object is left for the validator to refuse.
    private const string ReadObjectMethod = """

            private static JsonField? ReadObject(JsonElement patch, string name, HashSet<string> cleared)
            {
                if (!patch.TryGetProperty(name, out var value))
                {
                    return null;
                }

                if (value.ValueKind == JsonValueKind.Null)
                {
                    cleared.Add(name);
                    return null;
                }

                return JsonField.From(value);
            }
        """;

    private static string EndpointsFile(EntityDefinition entity)
    {
        var responseParams = string.Join(", ", entity.Fields.Select(static f => f.IsSecret ? $"bool {f.Name}IsSet" : $"{f.PropertyType} {f.Name}"));
        var show = string.Join(", ", entity.Fields.Select(static f => f.IsSecret ? $"!string.IsNullOrEmpty(entity.{f.Name})" : $"entity.{f.Name}"));
        // A list never carries long text or a JSON field (spec/api-conventions.md section 4): an entity that has some answers its lists with an item of its own, without them.
        var partial = entity.Fields.Any(static f => f.Long || f.IsJson);
        var item = partial ? "@Entity@ListItem" : "@Entity@Response";
        var toItem = partial ? "Item" : "Show";
        var listed = entity.Fields.Where(static f => !f.Long && !f.IsJson).ToList();
        var itemParams = string.Concat(listed.Select(static f => f.IsSecret ? $"bool {f.Name}IsSet, " : $"{f.PropertyType} {f.Name}, "));
        var itemShow = string.Concat(listed.Select(static f => f.IsSecret ? $"!string.IsNullOrEmpty(entity.{f.Name}), " : $"entity.{f.Name}, "));
        var deletedParams = entity.SoftDelete ? ", DateTimeOffset? DeletedAt, Guid? DeletedBy" : string.Empty;
        var deletedShow = entity.SoftDelete ? ", entity.DeletedAt, entity.DeletedBy" : string.Empty;
        var itemRecord = partial
            ? $"/// <summary>An item of a list of @Entity@: without the long text and JSON fields, which a list never carries and the read of one @Entity@ does (spec/api-conventions.md section 4).</summary>\npublic sealed record @Entity@ListItem(Guid Id, {itemParams}string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt{deletedParams});\n\n"
            : string.Empty;
        var itemMethod = partial
            ? $"\n\n    private static @Entity@ListItem Item(@Entity@ entity) => new(entity.Id, {itemShow}entity.Version, entity.CreatedAt, entity.UpdatedAt{deletedShow});"
            : string.Empty;
        var reads = string.Join(",\n", entity.ClientFields.Select(static f => f.IsJson
            ? $"            {f.Name} = ReadObject(patch, \"{f.Wire}\", cleared)"
            : f.IsText
            ? $"            {f.Name} = ReadText(patch, \"{f.Wire}\", cleared)"
            : $"            {f.Name} = ReadValue<{f.Clr}>(patch, \"{f.Wire}\", cleared)"));
        return $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            @UpdateBegin@
            using System.Text.Json;
            @UpdateEnd@
            using System.Text.Json.Serialization;
            using System.Threading.Tasks;
            using Eolent.Kernel.AspNetCore;{{(entity.SoftDelete ? "\nusing Eolent.Kernel.Data;" : string.Empty)}}{{(entity.Fields.Any(static f => f.IsJson) ? "\nusing Eolent.Kernel.Domain;" : string.Empty)}}
            using Eolent.Kernel.Errors;
            using Eolent.Kernel.Manifests;
            using @Ns@.Application;
            using @Ns@.Domain;
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Http;
            using Microsoft.AspNetCore.Routing;{{(entity.SoftDelete ? "\nusing Microsoft.Extensions.DependencyInjection;" : string.Empty)}}

            namespace @Ns@.Api;

            /// <summary>A @Entity@ as the API shows it: <c>id</c>, <c>createdAt</c> and <c>updatedAt</c> are on every persisted resource (spec/api-conventions.md section 4); <c>version</c> is the concurrency token.</summary>
            public sealed record @Entity@Response(Guid Id, {{responseParams}}, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt{{(entity.SoftDelete ? ", DateTimeOffset? DeletedAt, Guid? DeletedBy" : string.Empty)}});

            {{itemRecord}}/// <summary>The envelope of a list (spec/api-conventions.md section 5).</summary>
            public sealed record @Entity@ListResponse(IReadOnlyList<{{item}}> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

            /// <summary>The operations of the @Entity@. Each is declared once, with <c>EolentOperation</c>: the OpenAPI description and the manifest <c>operations</c> are generated from these declarations.</summary>
            public static class @Entity@Endpoints
            {
                private const string Module = @Module@Endpoints.Module;

                private const string CursorPurpose = "@modulekey@-@plural@";

                private static readonly ListQuerySpec Spec = new()
                {
            {{SortableLine(entity)}}
            {{FilterableLine(entity)}}
                    DefaultSort = new ListSort("createdAt", Descending: true),
                    Searchable = true,
                };

                /// <summary>Maps the operations of the @Entity@.</summary>
                public static IEndpointRouteBuilder Map@Entity@Operations(this IEndpointRouteBuilder endpoints)
                {
                    ArgumentNullException.ThrowIfNull(endpoints);
                    endpoints.MapGet("/api/v1/@segment@", (Func<HttpContext, @Entity@Service, ListCursorCodec, Task<IResult>>)ListAsync)
                        .RequirePermission("@Module@.@Plural@.Read")
                        .EolentOperation(Module, "@modulekey@@Plural@List", Tenancy.TenantScoped, "@Entity@", "The @Plural@ of the current tenant.")
                        .EolentList(Spec)
                        .Produces<@Entity@ListResponse>(StatusCodes.Status200OK);
            @CreateBegin@
                    endpoints.MapPost("/api/v1/@segment@", (Func<HttpContext, @Entity@Service, Task<IResult>>)CreateAsync)
                        .RequirePermission("@Module@.@Plural@.Create")
                        .EolentOperation(Module, "@modulekey@@Plural@Create", Tenancy.TenantScoped, "@Entity@", "Create a @Entity@.")
                        .Idempotent()
                        .Accepts<Create@Entity@>("application/json")
                        .EmitsETag()
                        .Produces<@Entity@Response>(StatusCodes.Status201Created);
            @CreateEnd@
                    endpoints.MapGet("/api/v1/@segment@/{@idparam@}", (Func<string, HttpContext, @Entity@Service, Task<IResult>>)GetAsync)
                        .RequirePermission("@Module@.@Plural@.Read")
                        .EolentOperation(Module, "@modulekey@@Plural@Get", Tenancy.TenantScoped, "@Entity@", "One @Entity@ of the current tenant.")
                        .EmitsETag()
                        .Produces<@Entity@Response>(StatusCodes.Status200OK);
            @UpdateBegin@
                    endpoints.MapPatch("/api/v1/@segment@/{@idparam@}", (Func<string, HttpContext, @Entity@Service, Task<IResult>>)UpdateAsync)
                        .RequirePermission("@Module@.@Plural@.Update")
                        .EolentOperation(Module, "@modulekey@@Plural@Update", Tenancy.TenantScoped, "@Entity@", "Change a @Entity@ (JSON Merge Patch).")
                        .Accepts<Update@Entity@>("application/merge-patch+json", "application/json")
                        .RequiresIfMatch()
                        .EmitsETag()
                        .Produces<@Entity@Response>(StatusCodes.Status200OK);
            @UpdateEnd@
            @DeleteMap@
            @SoftMap@
                    return endpoints;
                }

                private static @Entity@Response Show(@Entity@ entity) => new(entity.Id, {{show}}, entity.Version, entity.CreatedAt, entity.UpdatedAt{{(entity.SoftDelete ? ", entity.DeletedAt, entity.DeletedBy" : string.Empty)}});{{itemMethod}}

            @CreateBegin@
                private static async Task<IResult> CreateAsync(HttpContext context, @Entity@Service service)
                {
                    // An empty body, null or a body that is not JSON is a Malformed validation error (JsonBody); a body that is JSON but not valid is the validator's.
                    var request = await context.Request.ReadJsonBodyAsync<Create@Entity@>(context.RequestAborted).ConfigureAwait(false);
                    var entity = await service.CreateAsync(request, context.RequestAborted).ConfigureAwait(false);
                    context.Response.SetETag(entity);
                    return Results.Created($"/api/v1/@segment@/{entity.Id}", Show(entity));
                }

            @CreateEnd@
                private static async Task<IResult> GetAsync(string @idparam@, HttpContext context, @Entity@Service service)
                {
                    var entity = await service.GetRequiredAsync(ParseId(@idparam@), context.RequestAborted).ConfigureAwait(false);
                    context.Response.SetETag(entity);
                    return Results.Ok(Show(entity));
                }
            @UpdateBegin@

                private static async Task<IResult> UpdateAsync(string @idparam@, HttpContext context, @Entity@Service service)
                {
                    var entity = await service.GetRequiredAsync(ParseId(@idparam@), context.RequestAborted).ConfigureAwait(false);

                    // The precondition comes before the body is looked at: a stale or missing If-Match is 412 or 428 whatever the body says.
                    context.Request.CheckIfMatch(entity);

                    var patch = await context.Request.ReadJsonBodyAsync<JsonElement>(context.RequestAborted).ConfigureAwait(false);
                    if (patch.ValueKind != JsonValueKind.Object)
                    {
                        throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
                    }

                    // JSON Merge Patch: a property that is absent is left alone, null clears an optional field, a value of the wrong type is invalid.
                    var cleared = new HashSet<string>();
                    var change = new Update@Entity@
                    {
            {{reads.TrimEnd('\n')}}
            ,
                        Cleared = cleared,
                    };
                    await service.UpdateAsync(entity, change, context.RequestAborted).ConfigureAwait(false);
                    context.Response.SetETag(entity);
                    return Results.Ok(Show(entity));
                }
            @UpdateEnd@
            @DeleteHandler@
            @UpdateBegin@

                private static string? ReadText(JsonElement patch, string name, HashSet<string> cleared)
                {
                    if (!patch.TryGetProperty(name, out var value))
                    {
                        return null;
                    }

                    if (value.ValueKind == JsonValueKind.Null)
                    {
                        cleared.Add(name);
                        return null;
                    }

                    return value.ValueKind == JsonValueKind.String ? value.GetString() : throw new EolentValidationException([ValidationItem.Invalid("/" + name)]);
                }

                private static T? ReadValue<T>(JsonElement patch, string name, HashSet<string> cleared)
                    where T : struct
                {
                    if (!patch.TryGetProperty(name, out var value))
                    {
                        return null;
                    }

                    if (value.ValueKind == JsonValueKind.Null)
                    {
                        cleared.Add(name);
                        return null;
                    }

                    try
                    {
                        return value.Deserialize<T>();
                    }
                    catch (JsonException)
                    {
                        throw new EolentValidationException([ValidationItem.Invalid("/" + name)]);
                    }
                }{{(entity.ClientFields.Any(static f => f.IsJson) ? ReadObjectMethod : string.Empty)}}
            @UpdateEnd@

                private static async Task<IResult> ListAsync(HttpContext context, @Entity@Service service, ListCursorCodec codec)
                {
                    var request = ListQueryParser.Parse(context.Request, Spec);
                    var sort = request.Sort[0];{{(entity.SoftDelete ? "\n        // filter[deleted]=true lists the deleted rows (403 unless the caller may restore or purge); false is no filter.\n        var deleted = await SoftDeleteEndpoints.RequestsDeletedAsync(context, request, \"@Module@.@Plural@.Restore\", \"@Module@.@Plural@.Purge\").ConfigureAwait(false);\n" : string.Empty)}}
                    if (request.Sort.Count > 1)
                    {
                        // One property at a time.
                        throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
                    }

                    var filter = new @Entity@Filter({{FilterArgs(entity)}});
                    @Entity@Position? after = null;
                    if (request.Cursor is not null)
                    {
                        var position = codec.Decode(CursorPurpose, request, request.Cursor);
                        if (position.Count != 2 || !Guid.TryParse(position[1], out var id))
                        {
                            throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
                        }

                        after = new @Entity@Position(position[0], id);
                    }

                    int? total = request.IncludeTotal ? await {{(entity.SoftDelete ? "(deleted ? service.CountDeletedAsync(filter, context.RequestAborted) : service.CountAsync(filter, context.RequestAborted))" : "service.CountAsync(filter, context.RequestAborted)")}}.ConfigureAwait(false) : null;
                    var page = await {{(entity.SoftDelete ? "(deleted ? service.ListDeletedAsync(request.Limit, after, filter, context.RequestAborted) : service.ListAsync(request.Limit, after, filter, context.RequestAborted))" : "service.ListAsync(request.Limit, after, filter, context.RequestAborted)")}}.ConfigureAwait(false);
                    string? next = null;
                    if (page.HasMore)
                    {
                        var last = page.Items[^1];
                        next = codec.Encode(CursorPurpose, request, [@Entity@Order.Properties.KeyOf(last, sort.Property), last.Id.ToString()]);
                    }

                    return Results.Json(new @Entity@ListResponse([.. page.Items.Select({{toItem}})], next, total));
                }

            {{IdsHelper}}
                // An id that is not a UUID names nothing, like an id of another tenant: the same 404.
                private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();
            }

            """;
    }

    private static string ServiceTestsFile(EntityDefinition entity)
    {
        // A link to the entity itself has no row to point at in a memory store: the sample leaves it out.
        var sample = string.Join(", ", entity.ClientFields.Select(f => f.Reference == entity.Name ? "null" : f.Sample));
        var display = entity.Display;
        // The department of a row is never cleared: it is the owner.
        var optional = entity.ClientFields.FirstOrDefault(f => !f.Required && !(entity.Owned == "department" && f.Name == "DepartmentId"));
        var required = entity.ClientFields.FirstOrDefault(static f => f.Required);
        var extra = new StringBuilder();
        if (optional is not null)
        {
            extra.Append(CultureInfo.InvariantCulture, $$"""

                [Fact]
                public async Task An_optional_field_is_cleared_by_null_and_a_required_one_cannot_be()
                {
                    var (service, _, _) = Create();
                    var created = await service.CreateAsync(Valid(), CancellationToken.None);
                    await service.UpdateAsync(created, new Update@Entity@ { Cleared = new HashSet<string> { "{{optional.Wire}}" } }, CancellationToken.None);
                    Assert.Null(created.{{optional.Name}});
            """);
            if (required is not null)
            {
                extra.Append(CultureInfo.InvariantCulture, $$"""

                    await Assert.ThrowsAsync<EolentValidationException>(() => service.UpdateAsync(created, new Update@Entity@ { Cleared = new HashSet<string> { "{{required.Wire}}" } }, CancellationToken.None));
            """);
            }

            extra.Append("\n    }\n");
        }

        extra.Append(LoadTest(entity, sample));
        var invalid = display is { Required: true, Client: true }
            ? "    [Theory]\n    [InlineData(\"\")]\n    [InlineData(\"   \")]\n    public async Task A_@Display@_that_is_empty_is_refused_and_nothing_is_stored(string text)\n    {\n        var (service, store, unit) = Create();\n        await Assert.ThrowsAsync<EolentValidationException>(() => service.CreateAsync(Valid() with { @Display@ = text }, CancellationToken.None));\n        Assert.Empty(store.Rows);\n        Assert.Equal(0, unit.Commits);\n    }\n"
            : string.Empty;
        if (entity.Fields.FirstOrDefault(static f => f.Reference is not null) is { } reference)
        {
            // A reference to a row the tenant does not have: refused at the field's pointer, on create and on change, and nothing is stored.
            var pointer = "/" + reference.Wire;
            invalid += $$"""

                [Fact]
                public async Task A_{{reference.Wire}}_the_tenant_does_not_have_is_refused_at_its_pointer()
                {
                    var (service, store, unit) = Create();
                    var unknown = Guid.Parse("33333333-3333-4333-8333-333333333333");
                    var refused = await Assert.ThrowsAsync<EolentValidationException>(() => service.CreateAsync(Valid() with { {{reference.Name}} = unknown }, CancellationToken.None));
                    Assert.Contains(refused.Items, static i => i.Code == "Eolent.Validation.Invalid" && i.BodyPath == "{{pointer}}");
                    Assert.Empty(store.Rows);
                    var created = await service.CreateAsync(Valid(), CancellationToken.None);
                    refused = await Assert.ThrowsAsync<EolentValidationException>(() => service.UpdateAsync(created, new Update@Entity@ { {{reference.Name}} = unknown }, CancellationToken.None));
                    Assert.Contains(refused.Items, static i => i.BodyPath == "{{pointer}}");
                    Assert.Equal(1, unit.Commits);
                }

            """;
        }

        if (entity.ClientFields.FirstOrDefault(static f => f.Values is not null) is { } coded)
        {
            // A field of fixed values: another code is refused at its pointer on create and on change, and a create that names none takes the default.
            var pointer = "/" + coded.Wire;
            invalid += $$"""

                [Fact]
                public async Task A_{{coded.Wire}}_that_is_not_one_of_its_values_is_refused_at_its_pointer()
                {
                    var (service, store, unit) = Create();
                    var refused = await Assert.ThrowsAsync<EolentValidationException>(() => service.CreateAsync(Valid() with { {{coded.Name}} = "NoSuchValue" }, CancellationToken.None));
                    Assert.Contains(refused.Items, static i => i.Code == "Eolent.Validation.Invalid" && i.BodyPath == "{{pointer}}");
                    Assert.Empty(store.Rows);
                    var created = await service.CreateAsync(Valid(), CancellationToken.None);
                    refused = await Assert.ThrowsAsync<EolentValidationException>(() => service.UpdateAsync(created, new Update@Entity@ { {{coded.Name}} = "NoSuchValue" }, CancellationToken.None));
                    Assert.Contains(refused.Items, static i => i.BodyPath == "{{pointer}}");
                    Assert.Equal({{coded.Sample}}, created.{{coded.Name}});
                    Assert.Equal(1, unit.Commits);
                }

            """;
            if (coded.Default is not null)
            {
                invalid += $$"""

                    [Fact]
                    public async Task A_new_@entity@_without_a_{{coded.Wire}}_takes_the_default()
                    {
                        var (service, _, _) = Create();
                        var created = await service.CreateAsync(Valid() with { {{coded.Name}} = null }, CancellationToken.None);
                        Assert.Equal("{{coded.Default}}", created.{{coded.Name}});
                    }

                """;
            }
        }

        // The field the change tests change: the text that names a row, else any a client writes (not a secret, not the department that owns the row, not a bool, which Assert.Equal does not take).
        var changed = (display is { Client: true } ? display : null) ?? entity.ClientFields.FirstOrDefault(f => f.Type is not (FieldType.Secret or FieldType.Bool) && !(entity.Owned == "department" && f.Name == "DepartmentId"));
        var changes = changed is null ? string.Empty : $$"""

                [Fact]
                public async Task A_change_without_a_property_leaves_the_@entity@_alone()
                {
                    var (service, _, unit) = Create();
                    var created = await service.CreateAsync(Valid(), CancellationToken.None);
                    await service.UpdateAsync(created, new Update@Entity@(), CancellationToken.None);
                    Assert.Equal({{changed.Sample}}, created.{{changed.Name}});
                    Assert.Equal(2, unit.Commits);
                }

                [Fact]
                public async Task A_change_with_a_value_changes_the_@entity@()
                {
                    var (service, _, _) = Create();
                    var created = await service.CreateAsync(Valid(), CancellationToken.None);
                    await service.UpdateAsync(created, new Update@Entity@ { {{changed.Name}} = {{changed.OtherSample}} }, CancellationToken.None);
                    Assert.Equal({{changed.OtherSample}}, created.{{changed.Name}});
                }
            """;

        // The collections are used by the test of an optional field (a set of cleared names) and by the lookups of the referred entities.
        var collections = optional is not null || Targets(entity).Any() ? "using System.Collections.Generic;\n" : string.Empty;
        return $$"""
            using System;
            {{collections}}{{(NameNeedsCulture(entity) ? "using System.Globalization;\n" : string.Empty)}}using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            {{(entity.ClientFields.Any(static f => f.IsJson) ? "using Eolent.Kernel.Domain;\n" : string.Empty)}}using Eolent.Kernel.Errors;
            using Eolent.Kernel.Identifiers;
            {{(entity.NumberField is null ? string.Empty : "using Eolent.Kernel.Numbering;\n")}}using Eolent.Kernel.Persistence;
            {{(entity.Owned == "department" ? "using Eolent.Kernel.RecordAccess;\n" : string.Empty)}}{{(entity.Secrets.Count > 0 ? "using Eolent.Kernel.Settings;\nusing Microsoft.Extensions.Logging.Abstractions;\n" : string.Empty)}}using @Ns@.Application;
            using @Ns@.Contracts;

            namespace @Ns@.Tests;

            /// <summary>The use cases of the @Entity@, with the store replaced by the list in memory of <see cref="Memory@Entity@Store"/>: the rules are tested without a database.</summary>
            public sealed class @Entity@ServiceTests
            {
                private sealed class CountingUnit : IUnitOfWork
                {
                    public int Commits { get; private set; }

                    public Task CommitAsync(CancellationToken cancellationToken)
                    {
                        Commits++;
                        return Task.CompletedTask;
                    }
                }

                private sealed class Ids : IIdGenerator
                {
                    public Guid NewId() => Guid.CreateVersion7();
                }
            {{(entity.Owned == "department" ? "\n    private sealed class TestDepartments : IDepartmentMembership\n    {\n        public Task<System.Collections.Generic.IReadOnlyList<Guid>> ActiveDepartmentsOfAsync(Guid userId, CancellationToken cancellationToken) => Task.FromResult<System.Collections.Generic.IReadOnlyList<Guid>>([Guid.Parse(\"" + EntityDefinition.TestDepartment + "\")]);\n\n        public Task<bool> IsActiveAsync(Guid departmentId, CancellationToken cancellationToken) => Task.FromResult(true);\n    }\n" : string.Empty)}}
            {{(entity.NumberField is null ? string.Empty : SequencesFake)}}
            {{FakeLookups(entity).TrimEnd('\n')}}
            {{SecretTestSupport(entity).TrimEnd('\n')}}

                private static Create@Entity@ Valid() => {{(entity.Lookup ? "new Create@Entity@(" + sample + ") with { Code = \"C\" + Guid.NewGuid().ToString(\"N\")[..12] }" : "new(" + sample + ")")}};

                private static (@Entity@Service Service, Memory@Entity@Store Store, CountingUnit Unit) Create()
                {
                    var store = new Memory@Entity@Store();
                    var unit = new CountingUnit();
            {{(entity.Owned == "department" ? "        // The caller is a member of the sample department and may change every row: what the administrator of the API tests is.\n        _ = AmbientRecordScope.Use(new RecordScope(Guid.NewGuid(), [Guid.Parse(\"" + EntityDefinition.TestDepartment + "\")], new System.Collections.Generic.HashSet<string>(), new System.Collections.Generic.HashSet<string> { \"@modulekey@.@Entity@\" }));\n" : string.Empty)}}        return (new @Entity@Service(store, unit, new Ids(), TimeProvider.System{{FakeLookupArgs(entity)}}{{(entity.Secrets.Count > 0 ? ", Secrets()" : string.Empty)}}{{(entity.Owned == "department" ? ", new TestDepartments()" : string.Empty)}}{{(entity.NumberField is null ? string.Empty : ", new Sequences()")}}), store, unit);
                }

                [Fact]
                public async Task A_new_@entity@_is_stored_and_committed_once()
                {
                    var (service, store, unit) = Create();
                    var created = await service.CreateAsync(Valid(), CancellationToken.None);
                    Assert.Equal(created.Id, Assert.Single(store.Rows).Id);
                    Assert.Equal(1, unit.Commits);
                }

            {{invalid.TrimEnd('\n')}}
            {{SecretServiceTests(entity).TrimEnd('\n')}}

            {{changes.ToString().TrimStart('\n').TrimEnd('\n')}}
            {{extra.ToString().TrimEnd('\n')}}

                [Fact]
                public async Task A_@entity@_that_does_not_exist_is_not_found()
                {
                    var (service, _, _) = Create();
                    await Assert.ThrowsAsync<EolentException>(() => service.GetRequiredAsync(Guid.NewGuid(), CancellationToken.None));
                }

                [Fact]
                public async Task The_lookup_for_other_modules_finds_by_id_and_by_many_ids()
                {
                    var (service, _, _) = Create();
                    var first = await service.CreateAsync(Valid(), CancellationToken.None);
                    var second = await service.CreateAsync(Valid(), CancellationToken.None);
                    Assert.Equal(first.Id, (await service.GetAsync(first.Id, CancellationToken.None))?.Id);
                    Assert.Null(await service.GetAsync(Guid.NewGuid(), CancellationToken.None));
                    Assert.Equal(2, (await service.GetManyAsync([first.Id, second.Id, Guid.NewGuid()], CancellationToken.None)).Count);
                }

            {{ServiceSearchTest(entity)}}

                [Fact]
                public async Task The_total_counts_every_row_of_the_tenant()
                {
                    var (service, _, _) = Create();
                    await service.CreateAsync(Valid(), CancellationToken.None);
                    await service.CreateAsync(Valid(), CancellationToken.None);
                    Assert.Equal(2, await service.CountAsync(new @Entity@Filter(), CancellationToken.None));
                }
            @DeleteTest@
            @LookupBegin@

                [Fact]
                public async Task The_starting_rows_are_added_once_in_their_order()
                {
                    var (_, store, unit) = Create();
                    var seed = new @Entity@Seed(store, unit, new Ids(), TimeProvider.System);
                    await seed.SeedAsync(CancellationToken.None);
                    await seed.SeedAsync(CancellationToken.None);
                    var rows = store.Rows.OrderBy(static r => r.SortOrder).ToList();
                    Assert.Equal(@Entity@Seed.Rows.Select(static r => r.Code), rows.Select(static r => r.Code));
                    Assert.Equal(Enumerable.Range(1, @Entity@Seed.Rows.Count).Select(static i => i * 10), rows.Select(static r => r.SortOrder));
                    Assert.Equal(@Entity@Seed.Rows.Count == 0 ? 0 : 1, unit.Commits);
                }

                [Fact]
                public async Task A_code_another_row_has_is_refused_at_its_field()
                {
                    var (service, store, unit) = Create();
                    await service.CreateAsync(Valid() with { Code = "Taken" }, CancellationToken.None);
                    var refused = await Assert.ThrowsAsync<EolentValidationException>(() => service.CreateAsync(Valid() with { Code = "Taken" }, CancellationToken.None));
                    Assert.Contains(refused.Items, static i => i.Code == "Eolent.Validation.Invalid" && i.BodyPath == "/code");
                    Assert.Single(store.Rows);

                    var other = await service.CreateAsync(Valid() with { Code = "Other" }, CancellationToken.None);
                    refused = await Assert.ThrowsAsync<EolentValidationException>(() => service.UpdateAsync(other, new Update@Entity@ { Code = "Taken" }, CancellationToken.None));
                    Assert.Contains(refused.Items, static i => i.BodyPath == "/code");
                    Assert.Equal("Other", other.Code);
                    Assert.Equal(2, unit.Commits);

                    // Its own code is no conflict.
                    await service.UpdateAsync(other, new Update@Entity@ { Code = "Other" }, CancellationToken.None);
                    Assert.Equal(3, unit.Commits);
                }
            @LookupEnd@

                [Fact]
                public async Task The_lookup_refuses_an_unbounded_request()
                {
                    var (service, _, _) = Create();
                    var tooMany = Enumerable.Range(0, I@Entity@Lookup.MaxItems + 1).Select(static _ => Guid.NewGuid()).ToList();
                    await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.GetManyAsync(tooMany, CancellationToken.None));
                    await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.SearchAsync("a", I@Entity@Lookup.MaxItems + 1, CancellationToken.None));
                    await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.SearchAsync("a", 0, CancellationToken.None));
                }
            }

            """;
    }

    private static string ServiceSearchTest(EntityDefinition entity)
    {
        var (name, read) = entity.Display is not null
            ? ("The_search_of_the_list_ignores_the_case_and_is_bounded", "        var text = created.@Display@!;\n")
            : entity.NameKey is not null
            ? ("The_search_of_the_list_finds_by_the_key_and_is_bounded", "        var text = " + NameText(entity, "created") + ";\n        Assert.Equal(text, (await service.GetAsync(created.Id, CancellationToken.None))?.Name);\n")
            : ("The_search_of_the_list_finds_by_the_short_id_and_is_bounded", "        var text = " + NameText(entity, "created") + ";\n        Assert.Equal(text, (await service.GetAsync(created.Id, CancellationToken.None))?.Name);\n");
        var shortId = entity.Display is null && entity.NameKey is null
            ? "        Assert.Single(await service.SearchAsync(text[..4], 10, CancellationToken.None));\n        Assert.Empty(await service.SearchAsync(text[..3], 10, CancellationToken.None));\n        Assert.Single(await service.SearchAsync(string.Empty, 10, CancellationToken.None));\n"
            : string.Empty;
        return "    [Fact]\n    public async Task " + name + "()\n    {\n        var (service, _, _) = Create();\n        var created = await service.CreateAsync(Valid(), CancellationToken.None);\n" + read
            + "        Assert.Single(await service.SearchAsync(text.ToUpperInvariant(), 10, CancellationToken.None));\n        Assert.Single(await service.SearchAsync(text.ToLowerInvariant(), 10, CancellationToken.None));\n" + shortId
            + "        Assert.Empty(await service.SearchAsync(text + \"-no-such-text\", 10, CancellationToken.None));\n"
            + "        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.SearchAsync(\"a\", I@Entity@Lookup.MaxItems + 1, CancellationToken.None));\n"
            + "        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.SearchAsync(\"a\", 0, CancellationToken.None));\n    }";
    }

    // ----- The natural key (--key, --key-within): a unique index, FindByKeyAsync and RemoveAsync.

    // The parameters of FindByKeyAsync: the parent's id first when the key is unique within it.
    private static string KeyParams(EntityDefinition entity)
        => (entity.KeyWithinField is { } parent ? $"Guid {Camel(parent.Name)}, " : string.Empty) + $"{entity.KeyField!.Clr} {Camel(entity.KeyField.Name)}";

    private static string KeyArgs(EntityDefinition entity)
        => (entity.KeyWithinField is { } parent ? Camel(parent.Name) + ", " : string.Empty) + Camel(entity.KeyField!.Name);

    private static string KeyCondition(EntityDefinition entity, string row)
        => (entity.KeyWithinField is { } parent ? $"{row}.{parent.Name} == {Camel(parent.Name)} && " : string.Empty) + $"{row}.{entity.KeyField!.Name} == {Camel(entity.KeyField.Name)}";

    private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    private static string KeyStoreMembers(EntityDefinition entity)
    {
        if (entity.KeyField is not { } key)
        {
            return string.Empty;
        }

        var within = entity.KeyWithinField is { } parent ? $" within the {Camel(parent.Name)}" : string.Empty;
        return $$"""

                /// <summary>One tracked @Entity@ of the current tenant by its key{{within}} (the key the other side names it by), or null: what a sync looks up before it adds or changes a row.</summary>
                Task<@Entity@?> FindByKeyAsync({{KeyParams(entity)}}, CancellationToken cancellationToken);

                /// <summary>Marks a tracked row for deletion (a row the other side no longer has); the unit of work deletes it with the rest of the sync.</summary>
                Task RemoveAsync(@Entity@ entity, CancellationToken cancellationToken);

            """;
    }

    private static string KeyInfrastructureMembers(EntityDefinition entity)
    {
        if (entity.KeyField is null)
        {
            return string.Empty;
        }

        return $$"""

                /// <inheritdoc />
                public Task<@Entity@?> FindByKeyAsync({{KeyParams(entity)}}, CancellationToken cancellationToken)
                    => _context.Set<@Entity@>().SingleOrDefaultAsync(e => {{KeyCondition(entity, "e")}}, cancellationToken);

                /// <inheritdoc />
                public Task RemoveAsync(@Entity@ entity, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(entity);
                    _context.Set<@Entity@>().Remove(entity);
                    return Task.CompletedTask;
                }

            """;
    }

    // The unique index of the key replaces the plain index it would duplicate: the parent's reference index (the unique one starts with it) and the display's when the key is the display.
    private static string KeyIndex(EntityDefinition entity)
        => entity.KeyField is not { } key
            ? string.Empty
            : $"            entity.HasIndex(static e => new {{ e.TenantId, {(entity.KeyWithinField is { } parent ? "e." + parent.Name + ", " : string.Empty)}e.{key.Name} }}).IsUnique();";

    private static string KeyStoreTest(EntityDefinition entity)
    {
        if (entity.KeyField is not { } key)
        {
            return string.Empty;
        }

        var parent = entity.KeyWithinField;
        // The rows of the test: the display and the key (one assignment when the key is the display), and the parent's id.
        string Row(string display, string keyValue, string parentValue)
        {
            var parts = new List<string> { "Id = Guid.CreateVersion7()" };
            if (entity.Display is not null && key.Name != entity.Display.Name)
            {
                parts.Add($"@Display@ = {display}");
            }

            parts.Add($"{key.Name} = {keyValue}");
            if (parent is not null)
            {
                parts.Add($"{parent.Name} = {parentValue}");
            }

            parts.Add("CreatedAt = now");
            parts.Add("UpdatedAt = now");
            return "new @Entity@ { " + string.Join(", ", parts) + " }";
        }

        var first = parent is null ? string.Empty : "parent, ";
        return $$"""

                [Fact]
                public async Task A_row_is_found_by_its_key_in_its_tenant_only_and_removed_with_the_save()
                {
                    var database = Guid.NewGuid().ToString();
                    var now = DateTimeOffset.UtcNow;
            {{(parent is null ? string.Empty : "        var parent = Guid.Parse(\"11111111-1111-4111-8111-111111111111\");\n")}}        foreach (var tenant in new[] { TenantA, TenantB })
                    {
                        using var scope = AmbientTenantContext.Use(tenant);
                        await using var setup = Create(database);
                        setup.Set<@Entity@>().Add({{Row("\"Alpha\"", key.Sample, "parent")}});
                        await setup.SaveChangesAsync();
                    }

                    using (AmbientTenantContext.Use(TenantA))
                    {
                        await using var context = Create(database);
                        var store = new Ef@Entity@Store(context);
                        var found = await store.FindByKeyAsync({{first}}{{key.Sample}}, CancellationToken.None);
                        Assert.NotNull(found);
                        Assert.Equal(TenantA, found.TenantId);
                        Assert.Null(await store.FindByKeyAsync({{first}}{{key.OtherSample}}, CancellationToken.None));
            {{(parent is null ? string.Empty : $"            Assert.Null(await store.FindByKeyAsync(Guid.Parse(\"22222222-2222-4222-8222-222222222222\"), {key.Sample}, CancellationToken.None));\n")}}            await store.RemoveAsync(found, CancellationToken.None);
                        await context.SaveChangesAsync();
                        Assert.Null(await store.FindByKeyAsync({{first}}{{key.Sample}}, CancellationToken.None));
                    }

                    using (AmbientTenantContext.Use(TenantB))
                    {
                        await using var context = Create(database);
                        Assert.NotNull(await new Ef@Entity@Store(context).FindByKeyAsync({{first}}{{key.Sample}}, CancellationToken.None));
                    }
                }

            """;
    }

    // The store in memory that the tests of the use cases share (one per entity, written with it): a query added to the store interface is added here once, or in a partial class of its own beside it.
    // The series of the use-case tests: the memory store gives the numbers.
    private const string SequencesFake = """

            private sealed class Sequences : ISequenceAdmin
            {
                public Task EnsureAsync(string key, long first, CancellationToken cancellationToken) => Task.CompletedTask;

                public Task<long?> LastAsync(string key, CancellationToken cancellationToken) => Task.FromResult<long?>(null);
            }
        """;

    // The memory store numbers a new row as the data layer does when it is saved.
    private const string MemoryNumberedAdd = """
        private long _numbers;

            /// <inheritdoc />
            public void Add(@Entity@ entity)
            {
                if (entity.NumberSequenceKey is not null)
                {
                    entity.AssignNumber(++_numbers);
                }

                Rows.Add(entity);
            }
        """;

    private static string MemoryStoreFile(EntityDefinition entity)
    {
        var search = entity.Display is { } display
            ? (display.Required ? "r.@Display@.Contains(text, StringComparison.OrdinalIgnoreCase)" : "r.@Display@ is not null && r.@Display@.Contains(text, StringComparison.OrdinalIgnoreCase)")
            : entity.NameKey is not null ? NameText(entity, "r") + ".Contains(text, StringComparison.OrdinalIgnoreCase)"
            : "text.Length == 0 || (text.Length >= 4 && " + NameText(entity, "r") + ".Contains(text, StringComparison.OrdinalIgnoreCase))";
        var key = entity.KeyField is null
            ? string.Empty
            : $$"""

                /// <inheritdoc />
                public Task<@Entity@?> FindByKeyAsync({{KeyParams(entity)}}, CancellationToken cancellationToken)
                    => Task.FromResult(Rows.SingleOrDefault(r => {{KeyCondition(entity, "r")}}));

                /// <inheritdoc />
                public Task RemoveAsync(@Entity@ entity, CancellationToken cancellationToken)
                {
                    Rows.Remove(entity);
                    return Task.CompletedTask;
                }

            """;
        return $$"""
            using System;
            using System.Collections.Generic;
            {{(NameNeedsCulture(entity) ? "using System.Globalization;\n" : string.Empty)}}using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using @Ns@.Application;
            using @Ns@.Domain;

            namespace @Ns@.Tests;

            /// <summary>
            /// The store of the @Entity@ as a list in memory, for the tests of the use cases (one per entity, shared by every test file that needs it). It is written with the entity; when the store interface
            /// gets a query of its own, add it here once, or in a partial class beside this file, and no test file changes.
            /// </summary>
            internal sealed partial class Memory@Entity@Store : I@Entity@Store
            {
                /// <summary>The rows, as the tests see them.</summary>
                public List<@Entity@> Rows { get; } = [];

                /// <inheritdoc />
                public Task<@Entity@?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(r => r.Id == id));

                /// <inheritdoc />
                public Task<IReadOnlyList<@Entity@>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
                    => Task.FromResult<IReadOnlyList<@Entity@>>([.. Rows.Where(r => ids.Contains(r.Id))]);

                /// <inheritdoc />
                public Task<IReadOnlyList<@Entity@>> SearchAsync(string text, int limit, CancellationToken cancellationToken)
                    => Task.FromResult<IReadOnlyList<@Entity@>>([.. Rows.Where(r => {{search}}).Take(limit)]);

                /// <inheritdoc />
                public Task<@Entity@Page> ListAsync(int limit, @Entity@Position? after, @Entity@Filter filter, CancellationToken cancellationToken)
                    => Task.FromResult(new @Entity@Page([.. Rows.OrderByDescending(static r => r.CreatedAt).Take(limit)], Rows.Count > limit));

                /// <inheritdoc />
                public Task<int> CountAsync(@Entity@Filter filter, CancellationToken cancellationToken) => Task.FromResult(Rows.Count);
            @LookupBegin@

                /// <inheritdoc />
                public Task<bool> CodeTakenAsync(string code, Guid? except, CancellationToken cancellationToken)
                    => Task.FromResult(Rows.Any(r => r.Code == code && r.Id != except));
            @LookupEnd@
            {{key.TrimEnd('\n')}}

                /// <inheritdoc />
                {{(entity.NumberField is null ? "public void Add(@Entity@ entity) => Rows.Add(entity);" : MemoryNumberedAdd)}}
            @DeleteFake@
            @SoftFake@
            }

            """;
    }

    // The helper the use cases need, over a protector that keeps the purpose in front of the value: a test then sees under which purpose a value was written.
    private static string SecretTestSupport(EntityDefinition entity)
        => entity.Secrets.Count == 0
            ? string.Empty
            : """

                private sealed class PurposeProtector : ISecretProtector
                {
                    public string Protect(string purpose, string value) => purpose + "|" + new string([.. value.Reverse()]);

                    public bool TryUnprotect(string purpose, string protectedValue, out string value, out bool needsReencryption)
                    {
                        needsReencryption = false;
                        var readable = protectedValue.StartsWith(purpose + "|", StringComparison.Ordinal);
                        value = readable ? new string([.. protectedValue[(purpose.Length + 1)..].Reverse()]) : string.Empty;
                        return readable;
                    }
                }

                private static RecordSecret Secrets() => new(new PurposeProtector(), NullLogger<RecordSecret>.Instance);

            """;

    private static string SecretServiceTests(EntityDefinition entity)
        => string.Concat(entity.Secrets.Select(f => $$"""

                [Fact]
                public async Task The_{{f.Wire}}_is_stored_protected_for_its_row_and_an_absent_one_leaves_it_alone()
                {
                    var (service, store, unit) = Create();
                    var created = await service.CreateAsync(Valid(), CancellationToken.None);
                    var stored = created.{{f.Name}}!;
                    Assert.DoesNotContain({{f.Sample}}, stored, StringComparison.Ordinal);
                    Assert.Equal({{f.Sample}}, Secrets().Reveal(@Entity@Secrets.{{f.Name}}, created.Id, stored));
                    Assert.Null(Secrets().Reveal(@Entity@Secrets.{{f.Name}}, Guid.NewGuid(), stored));
                    await service.UpdateAsync(created, new Update@Entity@(), CancellationToken.None);
                    Assert.Equal(stored, created.{{f.Name}});
                    await service.UpdateAsync(created, new Update@Entity@ { {{f.Name}} = {{f.OtherSample}} }, CancellationToken.None);
                    Assert.Equal({{f.OtherSample}}, Secrets().Reveal(@Entity@Secrets.{{f.Name}}, created.Id, created.{{f.Name}}!));
                    await Assert.ThrowsAsync<EolentValidationException>(() => service.UpdateAsync(created, new Update@Entity@ { {{f.Name}} = string.Empty }, CancellationToken.None));
                    await Assert.ThrowsAsync<EolentValidationException>(() => service.CreateAsync(Valid() with { {{f.Name}} = string.Empty }, CancellationToken.None));
                    Assert.Single(store.Rows);
                    Assert.Equal(3, unit.Commits);
                }

            """));

    // How the store tests tell their rows apart: by the text field, else by an id made of the name.
    private static string Shown(EntityDefinition entity) => entity.Display?.Name ?? "Id";

    private static string Named(EntityDefinition entity, string name) => entity.Display is null ? $"IdOf(\"{name}\")" : $"\"{name}\"";

    // A row the store tests add gets a key of its own: the table has a unique index on the key, so several rows with the key left empty fail on a real database.
    private static string DistinctKey(EntityDefinition entity, EntityField? set = null)
        => entity.KeyField is { } key && key.Name != entity.Display?.Name && key.Name != set?.Name ? $", {key.Name} = {DistinctValue(key.Type, key.Length)}" : string.Empty;

    /// <summary>C# that gives another value of a key every time.</summary>
    internal static string DistinctValue(FieldType type, int length) => type switch
    {
        FieldType.String => length >= 32 ? "Guid.NewGuid().ToString(\"N\")" : $"Guid.NewGuid().ToString(\"N\")[..{length.ToString(CultureInfo.InvariantCulture)}]",
        FieldType.Guid => "Guid.NewGuid()",
        _ => "Guid.NewGuid().GetHashCode()",
    };

    private static string RowNamed(EntityDefinition entity, string variable) => entity.Display is null ? $"Id = IdOf({variable})" : $"Id = Guid.CreateVersion7(), @Display@ = {variable}";

    // The two rows a filter keeps, in the order the found ones are compared in: ids of names are not in the order of the names, so both sides are sorted.
    private static string Expected(EntityDefinition entity, string first, string second)
        => entity.Display is null ? $"new[] {{ IdOf(\"{first}\"), IdOf(\"{second}\") }}.Order()" : $"[\"{first}\", \"{second}\"]";

    private static string Comparer(EntityDefinition entity) => entity.Display is null ? string.Empty : "StringComparer.Ordinal";

    private static string IdOfHelper(EntityDefinition entity)
        => entity.Display is not null
            ? string.Empty
            : """

                    // A fixed id for a name, so that a test tells its rows apart: the name is the end of the id, so every name has its own short id.
                    private static Guid IdOf(string name)
                    {
                        var bytes = new byte[16];
                        System.Text.Encoding.ASCII.GetBytes(name).CopyTo(bytes, 16 - name.Length);
                        return new Guid(bytes, bigEndian: true);
                    }

                """;

    private static string StoreSearchTest(EntityDefinition entity)
    {
        if (entity.Display is not null)
        {
            return """
                    [Fact]
                    public async Task A_search_ignores_the_case_orders_by_the_name_and_stops_at_the_limit()
                    {
                        var database = Guid.NewGuid().ToString();
                        var now = DateTimeOffset.UtcNow;
                        await AddAsync(database, TenantA, "ticket 2", now);
                        await AddAsync(database, TenantA, "Ticket 1", now.AddMinutes(1));
                        await AddAsync(database, TenantA, "Other", now.AddMinutes(2));
                        await AddAsync(database, TenantB, "Ticket 3", now);

                        using var scope = AmbientTenantContext.Use(TenantA);
                        await using var context = Create(database);
                        var store = new Ef@Entity@Store(context);
                        // The names are chosen so that the order is the same whether the comparison is ordinal or by a culture: "Ticket 1" comes before "ticket 2" in both.
                        Assert.Equal(["Ticket 1", "ticket 2"], (await store.SearchAsync("TICK", 10, CancellationToken.None)).Select(static e => e.@Display@));
                        Assert.Equal(["Ticket 1"], (await store.SearchAsync("tick", 1, CancellationToken.None)).Select(static e => e.@Display@));
                        Assert.Empty(await store.SearchAsync("nothing like it", 10, CancellationToken.None));
                    }
                """;
        }

        if (entity.NameKey is not { } key)
        {
            return """
                    [Fact]
                    public async Task A_search_finds_the_short_id_from_four_characters_and_an_empty_one_lists_the_newest()
                    {
                        var database = Guid.NewGuid().ToString();
                        var now = DateTimeOffset.UtcNow;
                        await AddAsync(database, TenantA, "First", now);
                        await AddAsync(database, TenantA, "Second", now.AddMinutes(1));
                        await AddAsync(database, TenantB, "Third", now);

                        using var scope = AmbientTenantContext.Use(TenantA);
                        await using var context = Create(database);
                        var store = new Ef@Entity@Store(context);
                        var wanted = IdOf("First").ToString("N")[^8..];
                        Assert.Equal([IdOf("First")], (await store.SearchAsync(wanted.ToUpperInvariant(), 10, CancellationToken.None)).Select(static e => e.Id));
                        Assert.Equal([IdOf("First")], (await store.SearchAsync(wanted[..4], 10, CancellationToken.None)).Select(static e => e.Id));
                        Assert.Empty(await store.SearchAsync(wanted[..3], 10, CancellationToken.None));
                        Assert.Empty(await store.SearchAsync(IdOf("Third").ToString("N")[^8..], 10, CancellationToken.None));
                        Assert.Equal([IdOf("Second"), IdOf("First")], (await store.SearchAsync(string.Empty, 10, CancellationToken.None)).Select(static e => e.Id));
                        Assert.Equal([IdOf("Second")], (await store.SearchAsync(string.Empty, 1, CancellationToken.None)).Select(static e => e.Id));
                    }
                """;
        }

        // Three keys, two of which contain the needle, added out of their order.
        string Value(string number) => number + (key.Type == FieldType.Long ? "L" : string.Empty);
        var (low, high, other) = (Value("12"), Value("21"), Value("3"));
        const string needle = "1";
        return $$"""
                [Fact]
                public async Task A_search_finds_the_key_as_text_and_orders_by_the_key()
                {
                    var database = Guid.NewGuid().ToString();
                    var now = DateTimeOffset.UtcNow;
                    using (AmbientTenantContext.Use(TenantA))
                    {
                        await using var setup = Create(database);
                        foreach (var value in new[] { {{high}}, {{other}}, {{low}} })
                        {
                            setup.Set<@Entity@>().Add(new @Entity@ { Id = Guid.CreateVersion7(), {{key.Name}} = value, CreatedAt = now, UpdatedAt = now });
                        }

                        await setup.SaveChangesAsync();
                    }

                    using var scope = AmbientTenantContext.Use(TenantA);
                    await using var context = Create(database);
                    var store = new Ef@Entity@Store(context);
                    Assert.Equal([{{low}}, {{high}}], (await store.SearchAsync("{{needle}}", 10, CancellationToken.None)).Select(static e => e.{{key.Name}}));
                    Assert.Equal([{{low}}], (await store.SearchAsync("{{needle}}", 1, CancellationToken.None)).Select(static e => e.{{key.Name}}));
                    Assert.Equal(3, (await store.SearchAsync(string.Empty, 10, CancellationToken.None)).Count);
                    Assert.Empty(await store.SearchAsync("nothing like it", 10, CancellationToken.None));
                }
            """;
    }

    private static string StoreTestsFile(EntityDefinition entity) => $$"""
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;
        using Eolent.Kernel.Data;
        using Eolent.Kernel.Tenants;
        using @Ns@.Application;
        using @Ns@.Domain;
        using @Ns@.Infrastructure;
        using Microsoft.EntityFrameworkCore;

        namespace @Ns@.Tests;

        /// <summary>The store over the data layer, on the in-memory provider: tenant isolation and keyset paging. What the database itself enforces is tested on a real database in the repository's data tests.</summary>
        public sealed class @Entity@StoreTests
        {
            private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
            private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

            private sealed class TestContext(DbContextOptions<TestContext> options, ITenantContext tenant, IEnumerable<IModuleModel> models)
                : EolentDbContext(options, tenant, null, models);

            private static TestContext Create(string database)
                => new(new DbContextOptionsBuilder<TestContext>().UseInMemoryDatabase(database).Options, new AmbientTenantContext(), [new @Entity@Model()]);

            private static async Task AddAsync(string database, Guid tenant, string text, DateTimeOffset at)
            {
                using var scope = AmbientTenantContext.Use(tenant);
                await using var context = Create(database);
                var store = new Ef@Entity@Store(context);
                store.Add(new @Entity@ { {{RowNamed(entity, "text")}}{{DistinctKey(entity)}}, CreatedAt = at, UpdatedAt = at });
                await context.SaveChangesAsync();
            }
        {{IdOfHelper(entity)}}

            [Fact]
            public async Task A_tenant_sees_only_its_own_rows_and_the_data_layer_stamps_the_tenant_and_the_version()
            {
                var database = Guid.NewGuid().ToString();
                var now = DateTimeOffset.UtcNow;
                await AddAsync(database, TenantA, "Alpha", now);
                await AddAsync(database, TenantB, "Beta", now);

                using var scope = AmbientTenantContext.Use(TenantA);
                await using var context = Create(database);
                var found = Assert.Single(await new Ef@Entity@Store(context).SearchAsync(string.Empty, 10, CancellationToken.None));
                Assert.Equal({{Named(entity, "Alpha")}}, found.{{Shown(entity)}});
                Assert.Equal(TenantA, found.TenantId);
                Assert.False(string.IsNullOrEmpty(found.Version));
                Assert.Null(await new Ef@Entity@Store(context).GetAsync(Guid.NewGuid(), CancellationToken.None));
            }

            [Fact]
            public async Task A_list_is_newest_first_and_a_position_continues_after_the_last_item()
            {
                var database = Guid.NewGuid().ToString();
                var start = DateTimeOffset.UtcNow;
                for (var i = 0; i < 5; i++)
                {
                    await AddAsync(database, TenantA, $"Item {i}", start.AddMinutes(i));
                }

                using var scope = AmbientTenantContext.Use(TenantA);
                await using var context = Create(database);
                var store = new Ef@Entity@Store(context);
                var first = await store.ListAsync(2, null, new @Entity@Filter(), CancellationToken.None);
                Assert.Equal([{{Named(entity, "Item 4")}}, {{Named(entity, "Item 3")}}], first.Items.Select(static e => e.{{Shown(entity)}}));
                Assert.True(first.HasMore);
                var last = first.Items[^1];
                var second = await store.ListAsync(2, new @Entity@Position(@Entity@Order.Properties.KeyOf(last, "createdAt"), last.Id), new @Entity@Filter(), CancellationToken.None);
                Assert.Equal([{{Named(entity, "Item 2")}}, {{Named(entity, "Item 1")}}], second.Items.Select(static e => e.{{Shown(entity)}}));
                var third = await store.ListAsync(2, new @Entity@Position(@Entity@Order.Properties.KeyOf(second.Items[^1], "createdAt"), second.Items[^1].Id), new @Entity@Filter(), CancellationToken.None);
                Assert.Equal([{{Named(entity, "Item 0")}}], third.Items.Select(static e => e.{{Shown(entity)}}));
                Assert.False(third.HasMore);
            }

        {{StoreSearchTest(entity)}}

            [Fact]
            public async Task A_filter_of_id_keeps_the_rows_of_the_tenant_with_one_of_the_ids()
            {
                var database = Guid.NewGuid().ToString();
                var now = DateTimeOffset.UtcNow;
                foreach (var name in new[] { "One", "Two", "Three" })
                {
                    await AddAsync(database, TenantA, name, now);
                }

                await AddAsync(database, TenantB, "Other", now);
                Guid other;
                using (AmbientTenantContext.Use(TenantB))
                {
                    await using var theirs = Create(database);
                    other = (await theirs.Set<@Entity@>().SingleAsync()).Id;
                }

                using var scope = AmbientTenantContext.Use(TenantA);
                await using var context = Create(database);
                var store = new Ef@Entity@Store(context);
                var rows = (await store.ListAsync(10, null, new @Entity@Filter(), CancellationToken.None)).Items;
                var filter = new @Entity@Filter(Id: [.. rows.Where(static e => e.{{Shown(entity)}} != {{Named(entity, "Two")}}).Select(static e => e.Id), other]);
                Assert.Equal({{Expected(entity, "One", "Three")}}, (await store.ListAsync(10, null, filter, CancellationToken.None)).Items.Select(static e => e.{{Shown(entity)}}).Order({{Comparer(entity)}}));
                Assert.Equal(2, await store.CountAsync(filter, CancellationToken.None));
        @LookupBegin@
                Assert.Equal(2, (await store.ListAsync(10, null, filter with { SortBy = "sortOrder", Ascending = true }, CancellationToken.None)).Items.Count);
        @LookupEnd@
            }
        {{FilterStoreTest(entity)}}
        {{KeyStoreTest(entity)}}
        @DeleteStoreTest@
        @SoftStoreTest@
        }

        """;
}

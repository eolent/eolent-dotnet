using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Eolent.Cli.Db;

#pragma warning disable CA1305 // What is interpolated into the generated code is text and names, never a number or a date of a culture.

/// <summary>
/// The store tests of a generated module: on a real database, over tables made as the report describes them (the columns the module maps, what the adoption adds, no constraints of the other
/// application but the keys), with three rows in each. They hold what only the database can show: paging by the key, search, a record over several tables, its version, and the bound tenant.
/// </summary>
internal static class ImportStoreTests
{
    internal const int Rows = 3;

    public static GenFile File(string prefix, string p, GenModule module, IReadOnlyList<GenModule> others, IReadOnlyList<string> installed)
    {
        var sqlServer = module.Report.Database == "sqlserver";
        var provider = sqlServer ? "SqlServer" : "PostgreSql";
        var modules = others.Append(module).ToList();
        var schema = Schema(modules, sqlServer);
        var body = new StringBuilder();
        foreach (var entity in module.Entities)
        {
            body.Append(EntityTests(entity, sqlServer));
        }

        var text = $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using Eolent.Kernel.Data;
            using Eolent.Kernel.Data.{{provider}};
            using Eolent.Kernel.Modules;{{(module.Entities.Any(static e => ImportListCode.RecordUsings(e).Any()) ? "\nusing Eolent.Kernel.Persistence;" : "")}}
            using Eolent.Kernel.Tenants;
            using Eolent.Kernel.Testing.Data.{{provider}};{{string.Concat(installed.Select(m => $"\nusing {prefix}.{m}.Api;"))}}
            using {{p}}.Api;
            using {{p}}.Application;
            using Microsoft.EntityFrameworkCore;
            using Microsoft.Extensions.Configuration;
            using Microsoft.Extensions.DependencyInjection;

            namespace {{p}}.Tests;

            /// <summary>The stores on a real database, over tables as the report of the import describes them. Docker must be running.</summary>
            [Trait("Category", "Database")]
            public sealed class StoreTests(StoreTests.Database database) : IClassFixture<StoreTests.Database>
            {
                private static readonly Guid Bound = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
                private static readonly Guid Other = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

                private async Task InTenantAsync(Guid tenant, Func<IServiceProvider, Task> work)
                {
                    using var ambient = AmbientTenantContext.Use(tenant);
                    await using var scope = database.Services.CreateAsyncScope();
                    await work(scope.ServiceProvider);
                }
            {{body}}
                /// <summary>One server and one database for the tests of this class.</summary>
                public sealed class Database : IAsyncLifetime, IAsyncDisposable
                {
                    private static readonly string[] Schema =
                    [
            {{string.Join("\n", schema.Select(s => $"            {Literal(s)},"))}}
                    ];

                    private readonly {{provider}}TestServer _server = new();
                    private ServiceProvider? _services;

                    /// <summary>The connection string of the database, for the writes of the other application.</summary>
                    public string Connection { get; private set; } = string.Empty;

                    /// <summary>The application over the database.</summary>
                    public ServiceProvider Services => _services!;

                    public async Task InitializeAsync()
                    {
                        await _server.StartAsync();
                        var connection = _server.Database(Guid.NewGuid().ToString("N"), static created =>
                        {
                            using var context = new DbContext(new DbContextOptionsBuilder().UseEolent{{provider}}(created).Options);
                            foreach (var statement in Schema)
                            {
                                context.Database.ExecuteSqlRaw(statement);
                            }
                        });
                        Connection = connection;
                        var services = new ServiceCollection();
                        services.AddLogging();
                        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                        {
            {{string.Join("\n", modules.Select(m => $"                [\"Eolent:BoundTenants:{m.Key}\"] = Bound.ToString(),"))}}
                        }).Build());
                        services.AddEolent(static b => b{{string.Concat(installed.Select(m => $".AddModule(new {m}Module())"))}}.AddModule(new {{module.Name}}Module()));
                        services.AddEolentTenancy();
                        services.AddEolentData<TestContext>((_, o) => o.UseEolent{{provider}}(connection));
                        _services = services.BuildServiceProvider();
                    }

                    public async Task DisposeAsync()
                    {
                        if (_services is not null)
                        {
                            await _services.DisposeAsync();
                        }

                        await _server.DisposeAsync();
                    }

                    async ValueTask IAsyncDisposable.DisposeAsync() => await DisposeAsync();
                }

                private sealed class TestContext(DbContextOptions<TestContext> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
                    : EolentDbContext(options, tenant, catalog, models);
            }

            """;
        return new GenFile("StoreTests.cs", CSharpUsings.Sort(text), Test: true);
    }

    internal static string Literal(string text) => "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    internal static string Quote(string name, bool sqlServer) => sqlServer ? $"[{name.Replace("]", "]]", StringComparison.Ordinal)}]" : $"\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static string TableName(GenModule module, GenTable table, bool sqlServer) => Quote(module.Report.Schema, sqlServer) + "." + Quote(table.Source.Table, sqlServer);

    // The statements that make the tables and their rows. A table that two modules map is made once.
    private static List<string> Schema(List<GenModule> modules, bool sqlServer)
    {
        var statements = new List<string>();
        foreach (var schema in modules.Select(m => m.Report.Schema).Distinct(StringComparer.Ordinal))
        {
            statements.Add(sqlServer
                ? $"IF SCHEMA_ID('{schema}') IS NULL EXEC('CREATE SCHEMA {Quote(schema, true)}')"
                : $"CREATE SCHEMA IF NOT EXISTS {Quote(schema, false)}");
        }

        var made = new HashSet<string>(StringComparer.Ordinal);
        var newId = sqlServer ? "NEWID()" : "gen_random_uuid()";
        var number = 0;
        foreach (var module in modules)
        {
            foreach (var table in module.Tables.Where(t => made.Add(TableName(module, t, sqlServer))))
            {
                number++;
                var key = table.Source.Columns.First(c => c.Use == "key");
                // A key that the database gives comes from a sequence or a new UUID, so that the rows below can name theirs.
                var given = "";
                if (table.Source.Key!.Generated && table.KeyClr == "Guid")
                {
                    given = " DEFAULT " + newId;
                }
                else if (sqlServer && table.Source.Triggers is not null && table.Source.Key.Generated && table.KeyClr != "string")
                {
                    // A table with a trigger is written in the way that reads the key back with SCOPE_IDENTITY (ImportGenerator, HasTrigger).
                    given = " IDENTITY(1000,1)";
                }
                else if (table.Source.Key.Generated && table.KeyClr != "string")
                {
                    var sequence = Quote(module.Report.Schema, sqlServer) + "." + Quote("test_key_" + number.ToString(CultureInfo.InvariantCulture), sqlServer);
                    statements.Add($"CREATE SEQUENCE {sequence} START WITH 1000");
                    given = sqlServer ? $" DEFAULT (NEXT VALUE FOR {sequence})" : $" DEFAULT nextval('{sequence}')";
                }

                var columns = new List<string> { $"{Quote(table.KeyColumn, sqlServer)} {key.DatabaseType} PRIMARY KEY{given}" };
                var names = new List<string> { Quote(table.KeyColumn, sqlServer) };
                if (table.IdentifierMember == "Id")
                {
                    columns.Add($"{Quote("eolent_id", sqlServer)} {(sqlServer ? "uniqueidentifier" : "uuid")} NOT NULL UNIQUE DEFAULT {newId}");
                    names.Add(Quote("eolent_id", sqlServer));
                }

                if (sqlServer && table.VersionColumn == "eolent_version")
                {
                    columns.Add($"{Quote("eolent_version", true)} rowversion NOT NULL");
                }

                // A column the database fills itself is made and not written.
                var written = table.Columns.Where(c => c.Source.DatabaseType is not ("timestamp" or "rowversion") || !sqlServer).ToList();
                columns.AddRange(table.Columns.Select(c => $"{Quote(c.Source.Column, sqlServer)} {(sqlServer && c.Source.DatabaseType == "timestamp" ? "rowversion" : c.Source.DatabaseType)}{(c.Source.Nullable ? "" : " NOT NULL")}{(c.Defaulted ? " DEFAULT " + Value(c.Source, 1, sqlServer) : "")}"));
                names.AddRange(written.Select(c => Quote(c.Source.Column, sqlServer)));
                var name = TableName(module, table, sqlServer);
                statements.Add($"CREATE TABLE {name} ({string.Join(", ", columns)})");
                var rows = Enumerable.Range(1, Rows).Select(row =>
                {
                    var values = new List<string> { Value(key, row, sqlServer) };
                    if (table.IdentifierMember == "Id")
                    {
                        values.Add($"'00000000-0000-4000-9000-{(number * 16) + row:x12}'");
                    }

                    values.AddRange(written.Select(c => Value(c.Source, row, sqlServer)));
                    return $"({string.Join(", ", values)})";
                });
                var insert = $"INSERT INTO {name} ({string.Join(", ", names)}) VALUES {string.Join(", ", rows)}";
                statements.Add(given.StartsWith(" IDENTITY", StringComparison.Ordinal) ? $"SET IDENTITY_INSERT {name} ON; {insert}; SET IDENTITY_INSERT {name} OFF" : insert);
            }
        }

        return statements;
    }

    // The column that a statement writes with its own value to make a new version: the key, but for a table with a trigger on SQL Server, whose key is an identity here and cannot be written.
    internal static string Touched(GenTable table, bool sqlServer)
        => sqlServer && table.Source.Triggers is not null && table.Columns.FirstOrDefault(static c => c.Source.DatabaseType is not ("timestamp" or "rowversion")) is { } other ? other.Source.Column : table.KeyColumn;

    // A value of the column's type for a row: the rows of a table differ, and the row with the same number is the one a reference names.
    internal static string Value(ReportColumn column, int row, bool sqlServer)
    {
        var type = column.DatabaseType.Split('(', ' ')[0];
        var number = row.ToString(CultureInfo.InvariantCulture);
        var numeric = type is "int" or "integer" or "int2" or "int4" or "int8" or "bigint" or "smallint" or "tinyint" or "numeric" or "decimal" or "money" or "smallmoney";
        if (column.Codes is { Count: > 0 } codes)
        {
            var code = codes[(row - 1) % codes.Count].Value;
            return numeric ? code : $"'{code.Replace("'", "''", StringComparison.Ordinal)}'";
        }

        if (numeric)
        {
            // A decimal without digits before the point holds no whole number.
            return column.Precision is { } precision && column.Scale is { } scale && precision <= scale ? "0" : number;
        }

        return type switch
        {
            "bool" or "boolean" or "bit" => sqlServer ? (row % 2).ToString(CultureInfo.InvariantCulture) : row % 2 == 1 ? "true" : "false",
            "uuid" or "uniqueidentifier" => $"'00000000-0000-4000-8000-{row:x12}'",
            "date" => $"'2024-01-0{number}'",
            "timestamp" or "timestamptz" or "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset" => $"'2024-01-0{number} 10:00:00'",
            _ => $"'{Text(column, row)}'",
        };
    }

    private static string Text(ReportColumn column, int row)
    {
        var number = row.ToString(CultureInfo.InvariantCulture);
        return column.Length is 1 ? number : "v" + number;
    }

    // Every order and every filter of the list runs on the database: paged one by one, and asked for what the first record holds.
    private static string ListTests(GenEntity entity)
    {
        var name = entity.Name;
        var tests = new StringBuilder();
        foreach (var sort in entity.Sorts)
        {
            tests.Append($$"""


                    [Theory]
                    [InlineData(true)]
                    [InlineData(false)]
                    public Task {{name}}_list_is_paged_in_the_order_of_{{sort.Name}}(bool ascending) => InTenantAsync(Bound, async services =>
                    {
                        var store = services.GetRequiredService<I{{name}}Store>();
                        var filter = new {{name}}Filter(SortBy: {{Literal(sort.Wire)}}, Ascending: ascending);
                        var ids = new HashSet<Guid>();
                        {{name}}Position? after = null;
                        do
                        {
                            var page = (await store.ListAsync(1, after, filter, CancellationToken.None))!;
                            Assert.True(ids.Add(page.Items.Single().Id));
                            after = page.Next;
                        }
                        while (after is not null);

                        Assert.Equal({{Rows}}, ids.Count);
                    });
                """);
        }

        foreach (var filtered in entity.Filters)
        {
            var property = filtered.Property;
            var coded = filtered.Reference is null && property.Column.Source.Codes is not null;
            var asked = filtered.Reference is not null || coded || property.Type is "string" or "Guid"
                ? "[value]"
                : property.Column.AsText ? "new ValueFilter<long>([long.Parse(value, System.Globalization.CultureInfo.InvariantCulture)])"
                : property.Type == "DateTimeOffset" ? "new ValueFilter<DateTimeOffset>(null, value, null, value)" : $"new ValueFilter<{property.Type}>([value])";
            tests.Append($$"""


                    [Fact]
                    public Task {{name}}_list_is_filtered_by_{{filtered.Name}}() => InTenantAsync(Bound, async services =>
                    {
                        var store = services.GetRequiredService<I{{name}}Store>();
                        var all = (await store.ListAsync(10, null, new {{name}}Filter(), CancellationToken.None))!.Items;
                        var record = all.First(static r => (object?)r.{{filtered.Name}} is not null);
                        if (record.{{filtered.Name}} is { } value)
                        {
                            var found = (await store.ListAsync(10, null, new {{name}}Filter({{filtered.Name}}: {{asked}}), CancellationToken.None))!.Items;
                            Assert.Contains(record.Id, found.Select(static r => r.Id));
                            Assert.All(found, r => Assert.Equal(value, r.{{filtered.Name}}));
                        }
                    });
                """);
        }

        return tests.ToString();
    }

    private static string EntityTests(GenEntity entity, bool sqlServer)
    {
        var name = entity.Name;
        // A number that people use is searched by the number itself: the rows below have the keys 1, 2 and so on.
        var search = entity.Number is not null || entity.Display is not null
            ? $$"""


                        var found = (await store.ListAsync(10, null, new {{name}}Filter(SearchText: {{Literal(entity.Number is not null ? "2" : Text(entity.Display!.Column.Source, 2))}}), CancellationToken.None))!;
                        Assert.Single(found.Items);
                """
            : "";
        search += string.Concat(entity.Searched.Where(static x => !x.Part.Optional).Select(x => $$"""


                        Assert.Contains((await store.ListAsync(10, null, new {{name}}Filter(SearchText: {{Literal(Text(x.Column.Source, 2))}}), CancellationToken.None))!.Items, static r => r.{{x.Name}} == {{Literal(Text(x.Column.Source, 2))}});
                """));
        var parts = entity.Parts.Count > 1
            ? string.Concat(entity.Properties.Where(x => x.Part.Alias != "root" && x.Nullable).Select(x => $"\n        Assert.NotNull(record.{x.Name});"))
            : "";
        var version = new StringBuilder();
        if (entity.Versioned)
        {
            version.Append($$"""


                    [Fact]
                    public Task {{name}}_version_changes_when_any_of_its_rows_changes() => InTenantAsync(Bound, async services =>
                    {
                        var store = services.GetRequiredService<I{{name}}Store>();
                        var database = services.GetRequiredService<TestContext>().Database;
                        var record = (await store.ListAsync(1, null, new {{name}}Filter(), CancellationToken.None))!.Items[0];
                """);
            var seen = "record.Version";
            var step = 0;
            foreach (var part in entity.Parts)
            {
                var table = part.Table;
                var key = table.Source.Columns.First(c => c.Use == "key");
                var set = table.Columns.FirstOrDefault(c => c.Source.Column == table.VersionColumn) is { } reused
                    ? $"{Quote(reused.Source.Column, sqlServer)} = {Value(reused.Source, 9, sqlServer)}"
                    : $"{Quote(Touched(table, sqlServer), sqlServer)} = {Quote(Touched(table, sqlServer), sqlServer)}";
                var statement = $"UPDATE {Quote(entity.Schema, sqlServer)}.{Quote(table.Source.Table, sqlServer)} SET {set} WHERE {Quote(table.KeyColumn, sqlServer)} = {Value(key, 1, sqlServer)}";
                step++;
                version.Append($"\n        await database.ExecuteSqlRawAsync({Literal(statement)});\n        var after{step} = (await store.GetAsync(record.Id, CancellationToken.None))!.Version;\n        Assert.NotEqual({seen}, after{step});");
                seen = "after" + step.ToString(CultureInfo.InvariantCulture);
            }

            version.Append("\n    });");
        }

        var dangling = new StringBuilder();
        foreach (var property in entity.Properties.Where(static x => x.Column.Source is { Use: "reference", References.Enforced: not true }))
        {
            var table = property.Part.Table;
            var key = table.Source.Columns.First(c => c.Use == "key");
            string Set(int row) => Literal($"UPDATE {Quote(entity.Schema, sqlServer)}.{Quote(table.Source.Table, sqlServer)} SET {Quote(property.Column.Source.Column, sqlServer)} = {Value(property.Column.Source, row, sqlServer)} WHERE {Quote(table.KeyColumn, sqlServer)} = {Value(key, 1, sqlServer)}");
            dangling.Append($$"""


                    [Fact]
                    public Task {{name}}_is_shown_when_{{property.Name}}_names_a_record_that_is_gone() => InTenantAsync(Bound, async services =>
                    {
                        var store = services.GetRequiredService<I{{name}}Store>();
                        var database = services.GetRequiredService<TestContext>().Database;
                        var first = (await store.ListAsync(1, null, new {{name}}Filter(), CancellationToken.None))!.Items[0];
                        // The fixture has {{Rows}} rows in each table, so nothing has the key of a row 9.
                        await database.ExecuteSqlRawAsync({{Set(9)}});
                        try
                        {
                            Assert.Null((await store.GetAsync(first.Id, CancellationToken.None))!.{{property.Name}});
                            Assert.Equal({{Rows}}, (await store.ListAsync(10, null, new {{name}}Filter(), CancellationToken.None))!.Items.Count);
                        }
                        finally
                        {
                            await database.ExecuteSqlRawAsync({{Set(1)}});
                        }
                    });
                """);
        }

        return $$"""


                [Fact]
                public Task {{name}}_list_pages_by_a_cursor_in_the_order_of_the_key() => InTenantAsync(Bound, async services =>
                {
                    var store = services.GetRequiredService<I{{name}}Store>();
                    var first = (await store.ListAsync(2, null, new {{name}}Filter(), CancellationToken.None))!;
                    Assert.Equal(2, first.Items.Count);
                    Assert.NotNull(first.Next);
                    var second = (await store.ListAsync(2, first.Next, new {{name}}Filter(), CancellationToken.None))!;
                    Assert.Null(second.Next);
                    Assert.Equal({{Rows}}, first.Items.Concat(second.Items).Select(static r => r.Id).Distinct().Count());
                    var record = (await store.GetAsync(first.Items[0].Id, CancellationToken.None))!;
                    Assert.Equal(first.Items[0].Id, record.Id);{{parts}}{{search}}
                });{{ListTests(entity)}}{{version}}{{dangling}}

                [Fact]
                public async Task {{name}}_is_not_seen_in_another_tenant()
                {
                    var id = Guid.Empty;
                    await InTenantAsync(Bound, async services => id = (await services.GetRequiredService<I{{name}}Store>().ListAsync(1, null, new {{name}}Filter(), CancellationToken.None))!.Items[0].Id);

                    await InTenantAsync(Other, async services =>
                    {
                        var store = services.GetRequiredService<I{{name}}Store>();
                        Assert.Empty((await store.ListAsync(10, null, new {{name}}Filter(), CancellationToken.None))!.Items);
                        Assert.Null(await store.GetAsync(id, CancellationToken.None));
                        Assert.Equal(0, await store.CountAsync(new {{name}}Filter(), CancellationToken.None));
                    });
                }
            """;
    }
}

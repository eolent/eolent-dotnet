using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using static Eolent.Cli.Db.ImportStoreTests;

namespace Eolent.Cli.Db;

#pragma warning disable CA1305 // What is interpolated into the generated code is text and names, never a number or a date of a culture.

/// <summary>
/// The tests of the writers of a generated module, on a real database: what goes wrong when the other application writes the same tables (it changes, deletes or inserts a row of the record, or holds
/// one in a transaction, between the read and the write) and when an insert into a further table fails.
/// </summary>
internal static class ImportWriteTests
{
    public static GenFile File(string prefix, string p, GenModule module, IReadOnlyList<GenModule> others, IReadOnlyList<string> installed)
    {
        var sqlServer = module.Report.Database == "sqlserver";
        var provider = sqlServer ? "SqlServer" : "PostgreSql";
        var body = new StringBuilder();
        foreach (var entity in module.Entities.Where(static e => e.Writable))
        {
            body.Append(EntityTests(prefix, module, entity, sqlServer));
        }

        var text = $$"""
            using System;
            using System.Collections.Generic;
            using System.Text.Json;
            using System.Threading;
            using System.Threading.Tasks;
            using Eolent.Kernel.Data.{{provider}};
            using Eolent.Kernel.Domain;
            using Eolent.Kernel.Errors;
            using Eolent.Kernel.Tenants;
            using {{p}}.Application;
            using Microsoft.EntityFrameworkCore;
            using Microsoft.Extensions.DependencyInjection;

            namespace {{p}}.Tests;

            /// <summary>The writers on a real database, beside another application that writes the same tables. Docker must be running.</summary>
            [Trait("Category", "Database")]
            public sealed class WriteTests(StoreTests.Database database) : IClassFixture<StoreTests.Database>
            {
                private static readonly Guid Bound = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

                // Every operation of a request: a scope of its own.
                private async Task<T> InTenantAsync<T>(Func<IServiceProvider, Task<T>> work)
                {
                    using var ambient = AmbientTenantContext.Use(Bound);
                    await using var scope = database.Services.CreateAsyncScope();
                    return await work(scope.ServiceProvider);
                }

                // The other application: its own connection, which knows nothing of versions.
                private DbContext Shop() => new(new DbContextOptionsBuilder().UseEolent{{provider}}(database.Connection, retryOnTransientFailure: false).Options);

                private async Task ShopAsync(string statement, Guid id)
                {
                    await using var shop = Shop();
                    await shop.Database.ExecuteSqlRawAsync(statement.Replace("{id}", id.ToString(), StringComparison.Ordinal));
                }

                private async Task<int> CountAsync(string statement)
                {
                    await using var shop = Shop();
                    return await shop.Database.SqlQueryRaw<int>(statement).SingleAsync();
                }

                private static Action<T> IfMatch<T>(string version)
                    where T : IVersioned
                    => current =>
                    {
                        if (current.Version != version)
                        {
                            throw EolentException.PreconditionFailed();
                        }
                    };

                private static async Task RefusedAsync(int status, Func<Task> work) => Assert.Equal(status, (await Assert.ThrowsAnyAsync<EolentException>(work)).Status);
            {{body}}}

            """;
        return new GenFile("WriteTests.cs", CSharpUsings.Sort(text), Test: true);
    }

    // A value a request may give for a property; a reference is the identifier of a row that is there.
    private static string Sample(ImportWriteGenerator.Field field, int number)
    {
        var source = field.Column.Source;
        return field.Input switch
        {
            "string" when source.Codes is { Count: > 0 } codes => Literal(codes[0].Name ?? codes[0].Value),
            "string" => Literal(source.Length is 1 ? number.ToString(CultureInfo.InvariantCulture) : "w" + number.ToString(CultureInfo.InvariantCulture)),
            "int" or "long" => number.ToString(CultureInfo.InvariantCulture),
            "decimal" => source.Precision is { } precision && source.Scale is { } scale && precision <= scale ? "0" : number.ToString(CultureInfo.InvariantCulture),
            "bool" => "true",
            "DateOnly" => "\"2024-05-01\"",
            "DateTimeOffset" => "\"2024-05-01T10:00:00Z\"",
            _ => "\"00000000-0000-4000-8000-000000000009\"",
        };
    }

    private static string EntityTests(string prefix, GenModule module, GenEntity entity, bool sqlServer)
    {
        var name = entity.Name;
        var schema = Quote(module.Report.Schema, sqlServer);
        string Table(GenTable table) => schema + "." + Quote(table.Source.Table, sqlServer);
        var root = entity.Root;
        var key = Quote(root.KeyColumn, sqlServer);
        var byId = root.IdentifierIsKey ? "'{id}'" : $"(SELECT {key} FROM {Table(root)} WHERE {Quote("eolent_id", sqlServer)} = '{{id}}')";
        string Where(GenTable table) => $"{Quote(table.KeyColumn, sqlServer)} = {byId}";

        // The record the tests make has its first optional part.
        var first = entity.Source.OptionalParts.Count > 0 ? entity.Source.OptionalParts[0] : null;
        var fields = ImportWriteGenerator.Fields(entity).Where(f => !f.Part.Optional || f.Part.Alias == "o1").ToList();
        var values = new List<string>();
        var references = new List<string>();
        var chooser = first is null ? null : fields.Find(f => f.Part.Alias == "root" && f.Column.Source.Property == first.ChosenBy);
        foreach (var field in fields)
        {
            var value = Sample(field, 1);
            if (field.Column.Source.Use == "reference")
            {
                var reference = entity.References.First(r => r.Property == field.Property);
                var store = (reference.Module is null ? "" : $"global::{prefix}.{reference.Module}.Application.") + $"I{reference.Entity}Store";
                var variable = "to" + field.Name;
                references.Add($"var {variable} = (await services.GetRequiredService<{store}>().ListAsync(1, null, new(), CancellationToken.None))!.Items[0].Id;");
                value = variable;
            }
            else if (field == chooser)
            {
                var code = field.Column.Source.Codes?.Find(c => c.Value == first!.Value);
                value = field.Input == "string" ? Literal(code?.Name ?? first!.Value!) : first!.Value!;
            }

            values.Add($"[{Literal(field.Property.Wire)}] = {value},");
        }

        // The database holds nothing of these references: only the application keeps a request from naming a record that is not there.
        var unheld = fields.Exists(f => f != chooser && f.Column.Source is { Use: "reference", References.Enforced: not true });
        var changing = fields.Find(f => f != chooser && !f.Part.Optional && f.Column.Source.Use == "field" && f.Column.Source.Codes is null && f.Input is "string" or "int" or "long" or "decimal");
        var change = changing is null ? "[]" : $"new() {{ [{Literal(changing.Property.Wire)}] = {Sample(changing, 2)} }}";
        var text = new StringBuilder($$"""


                private async Task<{{name}}> Create{{name}}Async({{(unheld ? "string? unknown = null" : "")}}) => await InTenantAsync(async services =>
                {{{string.Concat(references.Select(r => "\n        " + r))}}
                    var values = new Dictionary<string, object?>
                    {
                        {{string.Join("\n            ", values)}}
                    };{{(unheld ? "\n        if (unknown is not null)\n        {\n            values[unknown] = Guid.Parse(\"00000000-0000-4000-9000-ffffffffffff\");\n        }\n" : "")}}
                    var body = JsonSerializer.SerializeToElement(values);
                    return await services.GetRequiredService<I{{name}}Writer>().CreateAsync(body, CancellationToken.None);
                });

                private Task<{{name}}> Change{{name}}Async(Guid id, Action<{{name}}> precondition) => InTenantAsync(services =>
                {
                    var body = JsonSerializer.SerializeToElement<Dictionary<string, object?>>({{change}});
                    return services.GetRequiredService<I{{name}}Writer>().UpdateAsync(id, body, precondition, CancellationToken.None);
                });

                private Task<{{name}}?> Read{{name}}Async(Guid id) => InTenantAsync(services => services.GetRequiredService<I{{name}}Store>().GetAsync(id, CancellationToken.None));

                [Fact]
                public async Task {{name}}_is_created_and_changed_as_one_record()
                {
                    var made = await Create{{name}}Async();
                    Assert.NotEqual(Guid.Empty, made.Id);
                    Assert.NotNull(await Read{{name}}Async(made.Id));
                    var changed = await Change{{name}}Async(made.Id, static _ => { });
                    Assert.Equal(made.Id, changed.Id);
                }
            """);
        if (entity.Versioned)
        {
            // The tables the record that the tests make has a row in.
            var statements = entity.Parts.Where(static part => !part.Optional || part.Alias == "o1").Select(part => part.Table.Columns.FirstOrDefault(c => c.Source.Column == part.Table.VersionColumn) is { } reused
                ? $"UPDATE {Table(part.Table)} SET {Quote(reused.Source.Column, sqlServer)} = {Value(reused.Source, 9, sqlServer)} WHERE {Where(part.Table)}"
                : $"UPDATE {Table(part.Table)} SET {Quote(Touched(part.Table, sqlServer), sqlServer)} = {Quote(Touched(part.Table, sqlServer), sqlServer)} WHERE {Where(part.Table)}").ToList();
            text.Append($$"""


                    [Fact]
                    public async Task {{name}}_refuses_a_version_that_the_other_application_made_old_and_writes_nothing()
                    {
                        string[] changes =
                        [
                            {{string.Join("\n            ", statements.Select(s => Literal(s) + ","))}}
                        ];
                        foreach (var statement in changes)
                        {
                            var made = await Create{{name}}Async();
                            await ShopAsync(statement, made.Id);
                            var now = (await Read{{name}}Async(made.Id))!.Version;
                            Assert.NotEqual(made.Version, now);
                            await RefusedAsync(412, () => Change{{name}}Async(made.Id, IfMatch<{{name}}>(made.Version)));
                            Assert.Equal(now, (await Read{{name}}Async(made.Id))!.Version);
                        }
                    }

                    [Fact]
                    public async Task {{name}}_waits_for_a_change_that_the_other_application_has_not_committed_and_then_refuses()
                    {
                        var made = await Create{{name}}Async();
                        await using var shop = Shop();
                        await using var transaction = await shop.Database.BeginTransactionAsync();
                        await shop.Database.ExecuteSqlRawAsync({{Literal(statements[^1])}}.Replace("{id}", made.Id.ToString(), StringComparison.Ordinal));
                        var change = Task.Run(() => Change{{name}}Async(made.Id, IfMatch<{{name}}>(made.Version)));
                        await Task.Delay(TimeSpan.FromSeconds(1));
                        Assert.False(change.IsCompleted);
                        await transaction.CommitAsync();
                        await RefusedAsync(412, () => change);
                    }
                """);
        }

        if (entity.Deletable)
        {
            // The rows of the record in the tables the record that the tests make has: all are there, then none is.
            var rows = entity.Parts.Where(static part => !part.Optional || part.Alias == "o1")
                .Select(part => $"SELECT COUNT(*) AS {Quote("Value", sqlServer)} FROM {Table(part.Table)}").ToList();
            text.Append($$"""


                    [Fact]
                    public async Task {{name}}_is_deleted_with_all_its_rows_and_only_at_the_version_that_was_read()
                    {
                        string[] tables =
                        [
                            {{string.Join("\n            ", rows.Select(s => Literal(s) + ","))}}
                        ];
                        var before = new List<int>();
                        foreach (var table in tables)
                        {
                            before.Add(await CountAsync(table));
                        }

                        var made = await Create{{name}}Async();
                        await RefusedAsync(412, () => Delete{{name}}Async(made.Id, static _ => throw EolentException.PreconditionFailed()));
                        Assert.NotNull(await Read{{name}}Async(made.Id));
                        await Delete{{name}}Async(made.Id, static _ => { });
                        Assert.Null(await Read{{name}}Async(made.Id));
                        for (var i = 0; i < tables.Length; i++)
                        {
                            Assert.Equal(before[i], await CountAsync(tables[i]));
                        }

                        await RefusedAsync(404, () => Delete{{name}}Async(made.Id, static _ => { }));
                    }

                    private Task<bool> Delete{{name}}Async(Guid id, Action<{{name}}> precondition) => InTenantAsync(async services =>
                    {
                        await services.GetRequiredService<I{{name}}Writer>().DeleteAsync(id, precondition, CancellationToken.None);
                        return true;
                    });
                """);
        }

        // A part that disappears or appears between the read and the write.
        var required = entity.Parts.Skip(1).FirstOrDefault(static x => !x.Optional);
        if (required is not null)
        {
            text.Append($$"""


                    [Fact]
                    public async Task {{name}}_is_not_found_when_the_other_application_removed_a_required_part()
                    {
                        var made = await Create{{name}}Async();
                        await ShopAsync({{Literal($"DELETE FROM {Table(required.Table)} WHERE {Where(required.Table)}")}}, made.Id);
                        await RefusedAsync(404, () => Change{{name}}Async(made.Id, static _ => { }));
                    }
                """);
        }

        if (entity.Versioned && entity.Parts.FirstOrDefault(static x => x.Alias == "o1") is { } optional)
        {
            var columns = optional.Table.Columns.Where(c => c.Source.DatabaseType != "rowversion" && !(sqlServer && c.Source.DatabaseType == "timestamp")).ToList();
            var names = string.Join(", ", columns.Select(c => Quote(c.Source.Column, sqlServer)).Prepend(Quote(optional.Table.KeyColumn, sqlServer)));
            var list = string.Join(", ", columns.Select(c => Value(c.Source, 1, sqlServer)).Prepend(byId));
            text.Append($$"""


                    [Fact]
                    public async Task {{name}}_refuses_a_version_from_before_the_other_application_removed_or_added_a_part()
                    {
                        var made = await Create{{name}}Async();
                        await ShopAsync({{Literal($"DELETE FROM {Table(optional.Table)} WHERE {Where(optional.Table)}")}}, made.Id);
                        await RefusedAsync(412, () => Change{{name}}Async(made.Id, IfMatch<{{name}}>(made.Version)));
                        var without = (await Read{{name}}Async(made.Id))!.Version;
                        await ShopAsync({{Literal($"INSERT INTO {Table(optional.Table)} ({names}) SELECT {list}")}}, made.Id);
                        await RefusedAsync(412, () => Change{{name}}Async(made.Id, IfMatch<{{name}}>(without)));
                    }
                """);
        }

        foreach (var field in fields.Where(f => f != chooser && f.Column.Source is { Use: "reference", References.Enforced: not true }))
        {
            var table = field.Part.Table;
            var column = Quote(field.Column.Source.Column, sqlServer);
            // Far from the rows the tests make.
            var missing = Value(field.Column.Source, field.Column.Source.DatabaseType.StartsWith("tinyint", StringComparison.Ordinal) ? 200 : 30000, sqlServer);
            var held = $"SELECT COUNT(*) AS {Quote("Value", sqlServer)} FROM {Table(table)} WHERE {column} = {missing}";
            text.Append($$"""


                    [Fact]
                    public async Task {{name}}_is_not_saved_with_a_{{field.Name}}_that_names_no_record()
                    {
                        var before = await CountAsync({{Literal($"SELECT COUNT(*) AS {Quote("Value", sqlServer)} FROM {Table(root)}")}});
                        await RefusedAsync(400, () => Create{{name}}Async({{Literal(field.Property.Wire)}}));
                        Assert.Equal(before, await CountAsync({{Literal($"SELECT COUNT(*) AS {Quote("Value", sqlServer)} FROM {Table(root)}")}}));
                        var made = await Create{{name}}Async();
                        var body = JsonSerializer.SerializeToElement(new Dictionary<string, object?> { [{{Literal(field.Property.Wire)}}] = Guid.Parse("00000000-0000-4000-9000-ffffffffffff") });
                        await RefusedAsync(400, () => InTenantAsync(services => services.GetRequiredService<I{{name}}Writer>().UpdateAsync(made.Id, body, static _ => { }, CancellationToken.None)));
                        Assert.Equal(made.{{field.Name}}, (await Read{{name}}Async(made.Id))!.{{field.Name}});
                    }

                    [Fact]
                    public async Task {{name}}_is_saved_though_{{field.Name}}_names_a_record_that_is_gone()
                    {
                        var made = await Create{{name}}Async();
                        var before = await CountAsync({{Literal(held)}});
                        await ShopAsync({{Literal($"UPDATE {Table(table)} SET {column} = {missing} WHERE {Where(table)}")}}, made.Id);
                        Assert.Null((await Read{{name}}Async(made.Id))!.{{field.Name}});
                        await Change{{name}}Async(made.Id, static _ => { });
                        // What a form sends back: nothing, as it read.
                        var body = JsonSerializer.SerializeToElement(new Dictionary<string, object?> { [{{Literal(field.Property.Wire)}}] = null });
                        await InTenantAsync(services => services.GetRequiredService<I{{name}}Writer>().UpdateAsync(made.Id, body, static _ => { }, CancellationToken.None));
                        Assert.Equal(before + 1, await CountAsync({{Literal(held)}}));
                    }
                """);
        }

        if (entity.Parts.Count > 1)
        {
            var second = entity.Parts[1].Table;
            var add = sqlServer
                ? $"ALTER TABLE {Table(second)} WITH NOCHECK ADD CONSTRAINT eolent_test_refuses CHECK (1 = 0)"
                : $"ALTER TABLE {Table(second)} ADD CONSTRAINT eolent_test_refuses CHECK (false) NOT VALID";
            var count = $"SELECT COUNT(*) AS {Quote("Value", sqlServer)} FROM {Table(root)}";
            text.Append($$"""


                    [Fact]
                    public async Task {{name}}_whose_insert_into_a_further_table_fails_leaves_nothing()
                    {
                        var before = await CountAsync({{Literal(count)}});
                        await ShopAsync({{Literal(add)}}, Guid.Empty);
                        try
                        {
                            // A constraint that the module does not know.
                            await Assert.ThrowsAsync<DatabaseRefusedException>(() => Create{{name}}Async());
                        }
                        finally
                        {
                            await ShopAsync({{Literal($"ALTER TABLE {Table(second)} DROP CONSTRAINT eolent_test_refuses")}}, Guid.Empty);
                        }

                        Assert.Equal(before, await CountAsync({{Literal(count)}}));
                    }
                """);
        }

        return text.Append('\n').ToString();
    }
}

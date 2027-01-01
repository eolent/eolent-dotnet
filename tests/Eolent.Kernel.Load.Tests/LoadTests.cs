using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Load.Tests;

public sealed class LoadTests
{
    private static readonly TimeZoneInfo Prague = TimeZoneInfo.FindSystemTimeZoneById("Europe/Prague");

    private static string Resource(string name)
    {
        using var reader = new System.IO.StreamReader(typeof(LoadTests).Assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }

    [Fact]
    public void The_pinned_vectors_of_the_specification_hold()
    {
        using var vectors = JsonDocument.Parse(Resource("load-vectors.json"));
        var root = vectors.RootElement;
        var key = LoadKey.FromBase64(root.GetProperty("loadKey").GetString());
        Assert.Equal(root.GetProperty("fingerprint").GetString(), key.Fingerprint);
        var tenant = root.GetProperty("tenantId").GetGuid();
        var records = root.GetProperty("records").EnumerateArray().ToList();
        Assert.NotEmpty(records);
        foreach (var record in records)
        {
            var values = record.GetProperty("key").EnumerateArray().Select(static v => v.GetString()!).ToList();
            var (legacyId, _) = LegacyIds.Of(record.GetProperty("source").GetString()!, record.GetProperty("name").GetString()!, values);
            Assert.Equal(record.GetProperty("legacyId").GetString(), legacyId);
            Assert.Equal(record.GetProperty("id").GetGuid(), key.IdOf(tenant, record.GetProperty("entity").GetString()!, legacyId));
        }
    }

    [Theory]
    [InlineData("from")]
    [InlineData("key")]
    [InlineData("record")]
    [InlineData("at")]
    [InlineData("kind")]
    [InlineData("kind.column")]
    [InlineData("kind.map")]
    public void A_history_entry_without_a_part_it_is_read_by_is_refused_before_anything_is_read(string part)
    {
        var mapping = JsonNode.Parse(
            """
            { "mappingVersion": "1", "source": "oldshop", "timeZone": "UTC",
              "entities": [{ "target": "Sales.Invoice", "from": "invoices", "key": ["id"], "fields": { "number": { "column": "number" } } }],
              "history": [{ "entity": "Sales.Invoice", "table": "invoices", "from": "changes", "key": ["id"], "record": ["invoice_id"], "at": "changed_at",
                "kind": { "column": "action", "map": { "U": "update" } }, "changes": [] }] }
            """)!;
        var history = mapping["history"]![0]!.AsObject();
        Assert.NotNull(LoadMapping.Parse(mapping.ToJsonString()));

        var path = part.Split('.');
        Assert.True((path.Length == 1 ? history : history[path[0]]!.AsObject()).Remove(path[^1]));
        var refused = Assert.Throws<LoadRefusedException>(() => LoadMapping.Parse(mapping.ToJsonString()));

        Assert.Contains("/history/0", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("SECRET")]
    [InlineData("not base64 SECRET!")]
    [InlineData("U0VDUkVU")]
    public void A_key_that_is_too_short_or_not_base64_is_refused_without_being_repeated(string? text)
    {
        var refused = Assert.Throws<LoadRefusedException>(() => LoadKey.FromBase64(text));

        Assert.Contains("EOLENT_LOAD_KEY", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", refused.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("U0VD", refused.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("'quoted", "'quoted")]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("'=1+1", "''=1+1")]
    [InlineData("'", "'")]
    public void A_cell_held_back_from_a_spreadsheet_is_read_back_as_it_was(string value, string written)
    {
        Assert.Equal(written, LoadCsv.Guard(value));
        Assert.Equal(value, LoadCsv.Unguard(written));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{ "field": "name", "compare": "lowercase" }]""")]
    public void A_merge_rule_that_compares_nothing_or_in_an_unknown_way_is_refused(string by)
    {
        var mapping = System.Text.Json.Nodes.JsonNode.Parse(Resource("valid-invoices"))!;
        mapping["merge"]![0]!["by"] = System.Text.Json.Nodes.JsonNode.Parse(by);

        Assert.Contains("/merge/0/by", Assert.Throws<LoadRefusedException>(() => LoadMapping.Parse(mapping.ToJsonString())).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("valid-minimal")]
    [InlineData("valid-invoices")]
    public void The_valid_examples_of_the_specification_are_read(string name) => Assert.NotEmpty(LoadMapping.Parse(Resource(name)).Entities);

    [Fact]
    public void Every_invalid_example_of_the_specification_is_refused()
    {
        var names = typeof(LoadTests).Assembly.GetManifestResourceNames().Where(static n => n.StartsWith("invalid-", StringComparison.Ordinal)).ToList();

        Assert.Equal(9, names.Count);
        Assert.All(names, static name => Assert.Throws<LoadRefusedException>(() => LoadMapping.Parse(Resource(name))));
    }

    [Theory]
    [InlineData("password", true)]
    [InlineData("password_hash", false)]
    [InlineData("user_Password", true)]
    [InlineData("client-secret", true)]
    [InlineData("RefreshToken", true)]
    [InlineData("API_KEY", true)]
    [InlineData("private-key", true)]
    [InlineData("secretary", false)]
    [InlineData("key", false)]
    public void Columns_are_secret_by_the_end_of_their_name(string column, bool secret) => Assert.Equal(secret, LoadPlan.IsSecretName(column));

    private static LoadPlan Plan(string fields, string entry = "\"target\": \"Shop.Item\", \"from\": \"items\", \"key\": [\"id\"]", string rest = "")
    {
        using var services = new ServiceCollection().AddLogging().AddEolent(static b => b.AddModule(new ShopModule())).BuildServiceProvider();
        var writers = new LoadWriter[]
        {
            new LoadWriter<Item> { Module = "shop", Entity = "Item", RecordType = typeof(Item), Create = static (_, _, record, _) => System.Threading.Tasks.Task.FromResult(record.Id) },
            new LoadWriter<Item> { Module = "shop", Entity = "Rate", RecordType = typeof(Item), Create = static (_, _, record, _) => System.Threading.Tasks.Task.FromResult(record.Id) },
        };
        var mapping = LoadMapping.Parse($$"""{ "mappingVersion": "1", "source": "old", "timeZone": "Europe/Prague"{{rest}}, "entities": [ { {{entry}}, "fields": { {{fields}} } } ] }""");
        return LoadPlan.Build(mapping, writers, [], services.GetRequiredService<IModuleCatalog>());
    }

    private const string Name = "\"name\": { \"column\": \"title\" }";

    [Theory]
    [InlineData(Name, "\"target\": \"Shop.Other\", \"from\": \"items\", \"key\": [\"id\"]", "", "no writer")]
    [InlineData(Name, "\"target\": \"Shop.Rate\", \"from\": \"items\", \"key\": [\"id\"]", "", "not tenant-scoped")]
    [InlineData(Name, "\"target\": \"Shop.Item\", \"from\": \"a_table_with_a_very_long_name_indeed\", \"key\": [\"id\"]", "", "shorter alias")]
    [InlineData(Name, "\"target\": \"Shop.Item\", \"from\": \"items\", \"key\": [\"api_key\"]", "", "secret")]
    [InlineData("\"name\": { \"column\": \"pin\" }", null, ", \"secretColumns\": [\"items.pin\"]", "secret")]
    [InlineData("\"name\": { \"column\": \"other.title\" }", null, "", "does not read")]
    [InlineData("\"name\": { \"column\": \"title\" }, \"colour\": { \"column\": \"c\" }", null, "", "not a field")]
    [InlineData("\"count\": { \"column\": \"n\" }", null, "", "name")]
    [InlineData(Name, null, ", \"history\": [ { \"entity\": \"Shop.Item\", \"table\": \"items\", \"from\": \"log\", \"key\": [\"id\"], \"record\": [\"item\"], \"at\": \"at\", \"user\": \"api_key\", \"kind\": { \"column\": \"k\", \"map\": { \"U\": \"update\" } }, \"changes\": [ { \"field\": \"name\", \"new\": \"v\", \"confirmed\": true } ] } ]", "secret")]
    [InlineData(Name, null, ", \"history\": [ { \"entity\": \"Shop.Item\", \"table\": \"items\", \"from\": \"log\", \"key\": [\"id\"], \"record\": [\"item\"], \"at\": \"at\", \"kind\": { \"column\": \"k\", \"map\": { \"U\": \"update\" } }, \"changes\": [ { \"field\": \"colour\", \"new\": \"v\", \"confirmed\": true } ] } ]", "not a field")]
    public void A_mapping_that_does_not_fit_the_application_is_refused_before_anything_is_read(string fields, string? entry, string rest, string problem)
    {
        var refused = Assert.Throws<LoadRefusedException>(() => entry is null ? Plan(fields, rest: rest) : Plan(fields, entry, rest));

        Assert.Contains(problem, refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"name\": { \"column\": \"a\", \"round\": true }", "\"round\" is for a decimal field")]
    [InlineData("\"name\": { \"user\": \"a\" }", "needs the \"users\" part")]
    public void A_rule_that_does_not_fit_its_field_is_refused(string fields, string message)
        => Assert.Contains(message, Assert.Throws<LoadRefusedException>(() => Plan(fields)).Message, StringComparison.Ordinal);

    private static PreparedRow Prepare(string fields, params object?[] row)
    {
        var plan = Plan(fields);
        return LoadValues.Prepare(plan, "old", plan.Entries[0], row);
    }

    [Theory]
    [InlineData("  Novák  ", "\"Novák\"")]
    [InlineData("Jana", "\"Jana\"")]
    public void Text_is_trimmed(string old, string expected) => Assert.Equal(expected, Prepare(Name, 1, old).Values["name"]!.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

    [Theory]
    [InlineData("", "", null)]
    [InlineData("   ", "", null)]
    [InlineData("   ", ", \"keepEmpty\": true", "")]
    public void A_text_that_is_empty_is_no_value_unless_the_mapping_keeps_it(string old, string rule, string? expected)
        => Assert.Equal(expected, (string?)Prepare("\"name\": { \"column\": \"title\"" + rule + " }", 1, old).Values["name"]);

    [Fact]
    public void An_optional_value_that_is_empty_changes_no_hash()
    {
        var without = Prepare(Name, 1, "x");
        var with = Prepare(Name + ", \"count\": { \"column\": \"n\" }", 1, "  ", "x");

        Assert.Equal(without.Hash, with.Hash);
        Assert.NotEqual(without.Hash, Prepare(Name, 1, "y").Hash);
    }

    [Theory]
    [InlineData("5.00", true)]
    [InlineData("5.5", false)]
    [InlineData("five", false)]
    public void A_whole_number_is_read_exactly_or_the_row_is_rejected(string old, bool accepted)
        => Assert.Equal(accepted, Prepare(Name + ", \"count\": { \"column\": \"n\" }", 1, old, "x").Rejection is null);

    [Theory]
    // In summer and in winter.
    [InlineData("2024-07-01T12:00:00", "2024-07-01T10:00:00Z")]
    [InlineData("2024-01-01T12:00:00", "2024-01-01T11:00:00Z")]
    // A time that does not exist is moved forward by the gap; one that exists twice is the earlier.
    [InlineData("2024-03-31T02:30:00", "2024-03-31T01:30:00Z")]
    [InlineData("2024-10-27T02:30:00", "2024-10-27T00:30:00Z")]
    [InlineData("2024-07-01T12:00:00+05:00", "2024-07-01T07:00:00Z")]
    public void A_moment_without_a_zone_is_read_in_the_zone_of_the_mapping(string old, string expected)
        => Assert.Equal(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), LoadValues.Moment(Prague, old));

    [Fact]
    public void A_web_host_refuses_to_start_a_load_program()
    {
        using var services = new ServiceCollection().AddEolent(static b => b.AddModule(new ShopModule())).AddEolentLoad().BuildServiceProvider();
        var app = new ApplicationBuilder(services);

        Assert.Throws<InvalidOperationException>(() => app.UseEolentTenancy());
        Assert.Throws<InvalidOperationException>(() => app.UseEolentAuthorization());
    }

    public sealed record Item(string Name, int? Count = null, Eolent.Kernel.Domain.JsonField? Data = null);

    private const string DataField = ", \"data\": { \"column\": \"j\" }";

    [Theory]
    [InlineData("{ \"b\" : 1 }", """{"b":1}""")]
    [InlineData("{}", "{}")]
    public void JSON_text_gives_a_json_field(string old, string expected)
        => Assert.Equal(expected, Prepare(Name + DataField, 1, old, old).Values["data"]!.ToJsonString());

    [Theory]
    [InlineData("[1]")]
    [InlineData("not json")]
    public void What_is_no_JSON_object_rejects_the_row(string old)
        => Assert.Equal(LoadRowException.Invalid, Prepare(Name + DataField, 1, "n", old).Rejection!.Code);

    [Fact]
    public async Task A_folder_gives_rows_with_the_same_key_one_after_another_also_when_the_key_is_in_a_joined_table()
    {
        var folder = System.IO.Directory.CreateTempSubdirectory("eolent-load-").FullName;
        try
        {
            var none = System.Threading.CancellationToken.None;
            await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(folder, "item.json"), """[{"id":1,"code_id":10},{"id":2,"code_id":20},{"id":3,"code_id":11}]""", none);
            await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(folder, "code.json"), """[{"id":10,"text":"B"},{"id":20,"text":"A"},{"id":11,"text":"B"}]""", none);
            await using var snapshot = await new FolderLoadSource(folder).OpenAsync(none);
            var read = new LoadRead { From = "item", Joins = [new LoadJoin("code", "id", "code_id")], Columns = [new LoadColumn(0, "text"), new LoadColumn(null, "id")], KeyLength = 1, IsSecret = static _ => false };

            var rows = new System.Collections.Generic.List<string>();
            await foreach (var row in snapshot.ReadAsync(read, none))
            {
                rows.Add($"{row[0]}{row[1]}");
            }

            Assert.Equal(["A2", "B1", "B3"], rows);
        }
        finally
        {
            System.IO.Directory.Delete(folder, true);
        }
    }

    private static PlanEntry Invoices() => new(
        new MappingEntry { Target = "Sales.Invoice", From = "invoices" },
        new LoadWriter<object> { Module = "sales", Entity = "Invoice", RecordType = typeof(object), Create = static (_, _, _, _) => Task.FromResult(Guid.Empty) },
        "Sales.Invoice");

    [Fact]
    public void History_of_an_entity_in_no_manifest_is_refused()
    {
        var problems = new List<string>();
        var mapping = new LoadMapping { Source = "oldshop", TimeZone = "UTC" };

        var built = PlanHistory.Build(mapping, [new MappingHistory { Entity = "Sales.Invoice", Table = "invoices", From = "changes" }], [Invoices()], [], problems);

        Assert.Empty(built);
        Assert.Contains("in no manifest", Assert.Single(problems), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("missing", "Eolent.Validation.Required")]
    [InlineData("unreadable", "Eolent.Validation.Invalid")]
    [InlineData("other", "Eolent.Validation.UnknownValue")]
    public void A_history_row_says_what_is_wrong_with_its_kind(string kind, string code)
    {
        var history = new PlanHistory
        {
            Mapping = new MappingHistory
            {
                Entity = "Sales.Invoice",
                Table = "invoices",
                From = "changes",
                Key = ["id"],
                Record = ["invoice"],
                At = "at",
                Kind = new MappingHistoryKind("action", new Dictionary<string, string> { ["U"] = "update" }),
            },
            Entry = Invoices(),
            Columns = new Dictionary<string, int> { ["id"] = 0, ["invoice"] = 1, ["at"] = 2, ["action"] = 3 },
            Changes = [],
            Read = new LoadRead { From = "changes", Columns = [], KeyLength = 1, IsSecret = static _ => false },
        };
        var plan = new LoadPlan { Entries = [], TimeZone = TimeZoneInfo.Utc, Series = [], History = [history] };
        object? value = kind switch { "missing" => null, "unreadable" => LoadBadValue.Instance, _ => "X" };

        var prepared = LoadHistoryValues.Prepare(plan, "oldshop", history, [1, 2, "2024-01-01T10:00:00", value]);

        Assert.Equal((code, "action"), (prepared.Rejection?.Code, prepared.Rejection?.Field));
    }

    private sealed class ShopModule : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(
            """{ "manifestVersion": "0.2", "name": "shop", "version": "0.1.0", "entities": [{ "name": "Item" }, { "name": "Rate", "tenancy": "none" }] }""", "shop", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }
}

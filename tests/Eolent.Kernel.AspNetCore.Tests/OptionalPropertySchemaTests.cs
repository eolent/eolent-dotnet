using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>spec/api-conventions.md section 4: a property is <c>required</c> in the description only when the server always writes its key.</summary>
public sealed class OptionalPropertySchemaTests
{
    private sealed record Answer(
        string Name,
        bool IsSet,
        string? Always,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Value,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? UpdatedAt);

    [Fact]
    public void A_property_that_is_left_out_when_null_is_not_required_and_the_others_are()
    {
        var schema = (JsonObject)OpenApiDocument.SchemaOf(typeof(Answer));

        var required = ((JsonArray)schema["required"]!).Select(static r => r!.GetValue<string>()).ToList();
        Assert.Equal(["name", "isSet", "always"], required);
        Assert.NotNull(schema["properties"]?["value"]);
        Assert.NotNull(schema["properties"]?["updatedAt"]);
    }

    [Fact]
    public void A_property_left_out_when_null_keeps_null_in_its_type()
    {
        var schema = (JsonObject)OpenApiDocument.SchemaOf(typeof(Answer));

        var updatedAt = schema["properties"]!["updatedAt"]!["type"]!;
        Assert.Contains("null", ((JsonArray)updatedAt).Select(static t => t!.GetValue<string>()));
    }

    private sealed record AllOptional([property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note);

    [Fact]
    public void A_schema_with_no_required_property_left_has_no_required_list()
    {
        var schema = (JsonObject)OpenApiDocument.SchemaOf(typeof(AllOptional));

        Assert.False(schema.ContainsKey("required"));
    }

    private sealed record Outer(string Id, Inner? Child, IReadOnlyList<Inner> Children);

    private sealed record Inner(string Cron, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Calendar, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Count);

    [Fact]
    public void A_nested_type_and_the_items_of_a_list_follow_the_same_rule_and_WhenWritingDefault_counts()
    {
        var schema = (JsonObject)OpenApiDocument.SchemaOf(typeof(Outer));

        var child = schema["properties"]!["child"]!.AsObject();
        Assert.Equal(["cron"], ((JsonArray)child["required"]!).Select(static r => r!.GetValue<string>()));
        var item = schema["properties"]!["children"]!["items"]!.AsObject();
        Assert.Equal(["cron"], ((JsonArray)item["required"]!).Select(static r => r!.GetValue<string>()));
    }
}

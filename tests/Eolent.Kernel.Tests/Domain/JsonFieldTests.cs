using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;

namespace Eolent.Kernel.Tests.Domain;

/// <summary>A JSON field (spec/api-conventions.md section 4): what it accepts, how long it is and how it compares.</summary>
public sealed class JsonFieldTests
{
    private static readonly JsonSerializerOptions Deep = new() { MaxDepth = 64 };

    [Fact]
    public void An_object_is_kept_without_white_space_and_equals_the_same_JSON_in_any_order()
    {
        var field = JsonField.Parse("""{ "b" : "ž \n \" 😀", "a" : [1.0, 1.5, 9007199254740991, null, true, {}] }""");

        Assert.Equal("""{"b":"ž \n \" 😀","a":[1,1.5,9007199254740991,null,true,{}]}""", field.Text);
        Assert.True(field.IsAcceptable);
        Assert.Null(field.Check("/data"));
        var other = JsonField.Parse("""{"a":[1,1.5,9007199254740991,null,true,{}],"b":"ž \n \" 😀"}""");
        // The texts differ, so the equality here is JsonElement.DeepEquals alone: it matches members by name, not by position.
        Assert.NotEqual(field.Text, other.Text);
        Assert.Equal(field, other);
        Assert.Equal(field.GetHashCode(), other.GetHashCode());
        Assert.NotEqual(JsonField.Parse("""{"a":1,"b":2}"""), JsonField.Parse("""{"b":1,"a":2}"""));
        Assert.Equal(JsonField.Parse("""{"a":{"x":1,"y":[{"p":1,"q":2}]},"b":2}"""), JsonField.Parse("""{"b":2,"a":{"y":[{"q":2,"p":1}],"x":1}}"""));
        Assert.NotEqual(field, JsonField.Parse("{}"));
    }

    [Fact]
    public void Of_two_members_with_one_name_the_last_is_kept() => Assert.Equal("""{"a":2}""", JsonField.Parse("""{"a":1,"a":2}""").Text);

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("\"{}\"")]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("""{"a":"x\u0000y"}""")]
    [InlineData("""{"x\u0000":1}""")]
    [InlineData("""{"a":"\ud800"}""")]
    [InlineData("""{"a":1e400}""")]
    public void What_is_no_object_or_holds_what_a_database_cannot_keep_is_invalid(string json)
    {
        var field = JsonSerializer.Deserialize<JsonField>(json)!;

        Assert.False(field.IsAcceptable);
        Assert.Equal("Eolent.Validation.Invalid", field.Check("/data")!.Code);
        Assert.Equal("/data", field.Check("/data")!.BodyPath);
    }

    [Fact]
    public void Thirty_two_levels_are_accepted_and_one_more_is_not()
    {
        static string Nested(int levels) => string.Concat(System.Linq.Enumerable.Repeat("{\"a\":", levels - 1)) + "{}" + new string('}', levels - 1);

        Assert.True(JsonField.Parse(Nested(JsonField.MaxDepth)).IsAcceptable);
        Assert.False(Read(Nested(JsonField.MaxDepth + 1)).IsAcceptable);
    }

    [Fact]
    public void The_length_is_that_of_the_text_without_white_space()
    {
        var field = JsonField.Parse("""{ "text" : "abc" }""");

        Assert.Null(field.Check("/data", 14));
        Assert.Equal("Eolent.Validation.TooLong", field.Check("/data", 13)!.Code);
    }

    [Fact]
    public void Text_that_is_no_JSON_object_does_not_parse()
    {
        Assert.Throws<FormatException>(() => JsonField.Parse("not json"));
        Assert.Throws<FormatException>(() => JsonField.Parse("[1]"));
    }

    [Fact]
    public void Members_named_like_secrets_are_left_out_of_an_audit_value_at_any_depth()
    {
        var node = AuditRedaction.WithoutSecrets(JsonNode.Parse("""{"name":"n","password":"p","list":[{"apiKey":"k","kept":1}],"nested":{"clientSecret":"s"}}"""));

        Assert.Equal("""{"name":"n","list":[{"kept":1}],"nested":{}}""", node!.ToJsonString());
    }

    private static JsonField Read(string json) => JsonSerializer.Deserialize<JsonField>(json, Deep)!;
}

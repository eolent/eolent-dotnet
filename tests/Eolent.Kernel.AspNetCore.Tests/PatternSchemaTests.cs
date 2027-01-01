using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>spec/api-conventions.md section 4: the description says what a string that stands for a 64-bit number holds.</summary>
public sealed class PatternSchemaTests
{
    private sealed record Numbered([property: RegularExpression("^(0|-?[1-9][0-9]*)$")] string Number, string Name);

    [Fact]
    public void The_pattern_of_a_property_is_described()
    {
        var schema = (JsonObject)OpenApiDocument.SchemaOf(typeof(Numbered));

        Assert.Equal("^(0|-?[1-9][0-9]*)$", schema["properties"]!["number"]!["pattern"]!.GetValue<string>());
        Assert.Null(schema["properties"]!["name"]!["pattern"]);
    }
}

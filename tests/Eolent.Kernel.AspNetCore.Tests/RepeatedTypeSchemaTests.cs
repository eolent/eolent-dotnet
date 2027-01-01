using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>A type that occurs twice in one body is written out in each place: a reference would point at the root of the whole document.</summary>
public sealed class RepeatedTypeSchemaTests
{
    private sealed record Address(string City);

    private sealed record Party(string Name, Address? Address);

    private sealed record Document(Party Seller, Party Customer, IReadOnlyList<Party> Others);

    [Fact]
    public void A_type_used_twice_has_no_reference_and_the_same_schema_in_each_place()
    {
        var schema = OpenApiDocument.SchemaOf(typeof(Document));

        Assert.DoesNotContain("$ref", schema.ToJsonString(), System.StringComparison.Ordinal);
        var properties = (JsonObject)schema["properties"]!;
        Assert.NotNull(properties["customer"]!["properties"]!["address"]!["properties"]!["city"]);
        Assert.NotNull(properties["others"]!["items"]!["properties"]!["address"]!["properties"]!["city"]);
    }
}

using System.Text.Json.Nodes;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>The description of a change by JSON Merge Patch: nothing in the body is required.</summary>
public sealed class MergePatchSchemaTests
{
    private sealed record Body(string Name, string? Note);

    [Fact]
    public void Only_the_merge_patch_content_has_no_required_property_and_the_plain_json_of_the_same_endpoint_keeps_its_own()
    {
        var content = OpenApiDocument.BodyContentOf(["application/merge-patch+json", "application/json"], typeof(Body));

        var patch = (JsonObject)content["application/merge-patch+json"]!["schema"]!;
        var plain = (JsonObject)content["application/json"]!["schema"]!;
        Assert.False(patch.ContainsKey("required"));
        Assert.True(plain.ContainsKey("required"));
        Assert.NotNull(patch["properties"]?["name"]);
    }
}

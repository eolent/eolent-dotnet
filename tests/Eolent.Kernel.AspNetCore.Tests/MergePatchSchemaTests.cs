using System.Text.Json.Nodes;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>The description of a change by JSON Merge Patch: nothing in the body is required.</summary>
public sealed class MergePatchSchemaTests
{
    private sealed record Body(string Name, string? Note);

    [Fact]
    public void A_merge_patch_body_has_no_required_property_and_a_plain_body_keeps_its_own()
    {
        var plain = (JsonObject)OpenApiDocument.BodySchemaOf(typeof(Body), mergePatch: false);
        var patch = (JsonObject)OpenApiDocument.BodySchemaOf(typeof(Body), mergePatch: true);

        Assert.True(plain.ContainsKey("required"));
        Assert.False(patch.ContainsKey("required"));
        Assert.NotNull(patch["properties"]?["name"]);
    }
}

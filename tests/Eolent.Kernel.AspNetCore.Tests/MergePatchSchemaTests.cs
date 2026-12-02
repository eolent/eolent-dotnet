using System.Text.Json.Nodes;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>The description of a change by JSON Merge Patch: nothing in the body is required, in any content type a PATCH accepts.</summary>
public sealed class MergePatchSchemaTests
{
    private sealed record Body(string Name, string? Note);

    [Fact]
    public void A_patch_operation_has_no_required_property_in_any_content_type()
    {
        var content = OpenApiDocument.BodyContentOf(["application/merge-patch+json", "application/json"], typeof(Body), patch: true);

        Assert.False(((JsonObject)content["application/merge-patch+json"]!["schema"]!).ContainsKey("required"));
        Assert.False(((JsonObject)content["application/json"]!["schema"]!).ContainsKey("required"));
    }

    [Fact]
    public void Outside_a_patch_only_the_merge_patch_content_has_no_required_property_and_the_plain_json_of_the_same_endpoint_keeps_its_own()
    {
        var content = OpenApiDocument.BodyContentOf(["application/merge-patch+json", "application/json"], typeof(Body));

        var patch = (JsonObject)content["application/merge-patch+json"]!["schema"]!;
        var plain = (JsonObject)content["application/json"]!["schema"]!;
        Assert.False(patch.ContainsKey("required"));
        Assert.True(plain.ContainsKey("required"));
        Assert.NotNull(patch["properties"]?["name"]);
    }
}

using System;
using Eolent.Kernel.Manifests;

namespace Eolent.Kernel.Tests;

/// <summary>What a manifest that declares <c>history</c> must hold (hub spec/history.md section 1).</summary>
public sealed class HistoryManifestTests
{
    private static string Manifest(string permissions, string entities)
        => $$"""{ "manifestVersion": "0.2", "name": "sales", "version": "0.1.0", "permissions": [ {{permissions}} ], "entities": [ {{entities}} ] }""";

    private const string Permission = """{ "name": "Sales.Orders.ReadHistory" }""";

    [Fact]
    public void A_history_with_its_tenant_permission_loads()
    {
        var manifest = ManifestLoader.Load(Manifest(Permission, """{ "name": "Order", "history": true }"""), "sales");

        Assert.True(Assert.Single(manifest.Entities).History);
    }

    [Theory]
    [InlineData("", """{ "name": "Order", "history": true }""", "ReadHistory")]
    [InlineData("""{ "name": "Sales.Orders.ReadHistory", "scope": "host" }""", """{ "name": "Order", "history": true }""", "ReadHistory")]
    [InlineData(Permission, """{ "name": "Order", "history": true, "auditing": false }""", "audited")]
    [InlineData(Permission, """{ "name": "Order" }, { "name": "OrderLine", "linesOf": "Sales.Order", "history": true }""", "lines")]
    public void A_history_that_cannot_be_kept_is_refused_at_load(string permissions, string entities, string said)
    {
        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load(Manifest(permissions, entities), "sales"));

        Assert.Contains(said, exception.Message, StringComparison.Ordinal);
    }
}

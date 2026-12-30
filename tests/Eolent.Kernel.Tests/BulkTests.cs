using System;
using Eolent.Kernel.Manifests;

namespace Eolent.Kernel.Tests;

/// <summary>What a manifest says about the operations over many records (spec/many-rows.md section 7).</summary>
public sealed class BulkTests
{
    private static string Manifest(string permissions, string entity, string operations = "")
        => $$"""{ "manifestVersion": "0.2", "name": "sales", "version": "0.1.0", "permissions": [ {{permissions}} ], "entities": [ {{entity}} ], "operations": [ {{operations}} ] }""";

    private const string Many = """{ "name": "Sales.Orders.DeleteMany", "displayName": "Delete many" }, { "name": "Sales.Orders.ChangeMany", "displayName": "Change many" }""";

    private const string Delete = """{ "operationId": "salesOrdersDelete", "method": "DELETE", "path": "/api/v1/orders/{orderId}", "entity": "Order", "tenancy": "tenantScoped" }""";

    private static string Restore(string permission) => $$"""{ "operationId": "salesOrdersRestoreMany", "method": "POST", "path": "/api/v1/orders/actions/restore-many", "entity": "Order", "tenancy": "tenantScoped", "permission": "{{permission}}" }""";

    [Fact]
    public void An_entity_with_the_permissions_of_many_is_loaded()
        => Assert.True(ManifestLoader.Load(Manifest(Many, """{ "name": "Order", "bulk": true }"""), "sales").Entities[0].Bulk);

    [Theory]
    [InlineData("", """{ "name": "Order", "bulk": true }""", "", "declares no DeleteMany or ChangeMany permission")]
    [InlineData("""{ "name": "Sales.Orders.ChangeMany", "displayName": "Change many" }""", """{ "name": "Order", "bulk": true }""", Delete, "<Plural>.DeleteMany")]
    public void A_missing_permission_is_refused(string permissions, string entity, string operations, string problem)
        => Refused(Manifest(permissions, entity, operations), problem);

    [Fact]
    public void Restore_many_needs_soft_delete_and_the_permission_of_delete_many()
    {
        Refused(Manifest(Many, """{ "name": "Order", "bulk": true }""", Delete + ", " + Restore("Sales.Orders.DeleteMany")), "only an entity with soft delete restores");
        Refused(Manifest(Many, """{ "name": "Order", "bulk": true, "softDelete": true }""", Delete + ", " + Restore("Sales.Orders.ChangeMany")), "needs the entity's DeleteMany permission");
    }

    [Fact]
    public void Lines_have_no_operations_of_many()
        => Refused(Manifest(Many, """{ "name": "Order" }, { "name": "OrderLine", "linesOf": "Sales.Order", "bulk": true }"""), "bulk");

    private static void Refused(string manifest, string problem)
    {
        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load(manifest, "sales"));
        Assert.Contains(problem, exception.Message, StringComparison.Ordinal);
    }
}

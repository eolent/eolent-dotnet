using System;
using System.Collections.Generic;
using System.Linq;
using Eolent.Cli.Db;

namespace Eolent.Cli.Tests;

public sealed class DbImportPlannerTests
{
    [Theory]
    [InlineData("remark", true, "id")]
    [InlineData("remark", false, "remark")]
    [InlineData("name", true, "name")]
    public void A_column_that_may_be_empty_names_a_record_only_where_it_says_it_is_a_name(string column, bool nullable, string shown)
    {
        var table = new DbTable { Name = "order_lines" };
        table.Columns.Add(new DbColumn { Name = "id", Type = "integer", BaseType = "int4" });
        table.Columns.Add(new DbColumn { Name = column, Type = "varchar(100)", BaseType = "varchar", Length = 100, Nullable = nullable });
        table.PrimaryKey.Add("id");
        var schema = new DbSchema { Kind = DbKind.PostgreSql, ServerVersion = "18", MajorVersion = 18, Schema = "shop" };
        schema.Tables.Add(table);

        var report = ImportPlanner.Plan(new PlanInput("Sales", schema, null, null, null, new Dictionary<string, EarlierTable>(StringComparer.Ordinal)));

        Assert.Equal(shown, Assert.Single(report.Entities).DisplayField ?? "id");
    }

    [Fact]
    public void A_whole_number_key_without_a_name_is_asked_about_and_the_columns_are_chosen_by_what_they_say()
    {
        var customers = Table("customers", ("id", "int4", false, null), ("name", "varchar", false, 100));
        var orders = Table("orders", ("id", "int4", false, null), ("due_on", "date", false, null), ("total", "numeric", false, null), ("remark", "text", true, null),
            ("discount", "numeric", true, null), ("state", "varchar", false, 1), ("customer_id", "int4", false, null));
        orders.ForeignKeys.Add(new DbForeignKey("orders_customer", ["customer_id"], "shop", "customers", ["id"]));
        var schema = new DbSchema { Kind = DbKind.PostgreSql, ServerVersion = "18", MajorVersion = 18, Schema = "shop" };
        schema.Tables.Add(customers);
        schema.Tables.Add(orders);
        orders.Columns.Single(c => c.Name == "state").Codes = ["N", "P"];

        var report = ImportPlanner.Plan(new PlanInput("Sales", schema, null, null, null, new Dictionary<string, EarlierTable>(StringComparer.Ordinal)));

        var order = report.Entities.Single(e => e.Root == "orders");
        Assert.Null(report.Table("customers")!.Key!.Shown);
        Assert.Equal("number", report.Table("orders")!.Key!.Shown!.Property);
        Assert.Equal(["customerId", "state", "total", "dueOn"], ImportPlanner.ListColumns(report, order));
    }

    [Fact]
    public void A_list_by_a_reference_to_a_table_without_an_entity_is_a_problem_of_the_report()
    {
        var customers = Table("customers", ("id", "int4", false, null), ("name", "varchar", false, 100));
        var orders = Table("orders", ("id", "int4", false, null), ("customer_id", "int4", false, null));
        orders.ForeignKeys.Add(new DbForeignKey("orders_customer", ["customer_id"], "shop", "customers", ["id"]));
        var schema = new DbSchema { Kind = DbKind.PostgreSql, ServerVersion = "18", MajorVersion = 18, Schema = "shop" };
        schema.Tables.Add(customers);
        schema.Tables.Add(orders);
        var earlier = new Dictionary<string, EarlierTable>(StringComparer.Ordinal);
        var first = ImportPlanner.Plan(new PlanInput("Sales", schema, null, null, null, earlier));
        first.Entities.RemoveAll(e => e.Root == "customers");

        var again = ImportPlanner.Plan(new PlanInput("Sales", schema, null, first, null, earlier));

        Assert.Contains(again.Problems, p => p.Contains("filterBy names customerId, which refers to a table without an entity", StringComparison.Ordinal));
    }

    private static DbTable Table(string name, params (string Name, string Type, bool Nullable, int? Length)[] columns)
    {
        var table = new DbTable { Name = name };
        foreach (var (column, type, nullable, length) in columns)
        {
            table.Columns.Add(new DbColumn { Name = column, Type = type, BaseType = type, Length = length, Nullable = nullable });
        }

        table.PrimaryKey.Add("id");
        return table;
    }
}

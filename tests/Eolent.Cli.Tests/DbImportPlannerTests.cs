using System;
using System.Collections.Generic;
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
}

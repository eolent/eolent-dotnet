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
    public void The_time_of_a_create_is_a_column_where_there_is_no_other_date_and_the_time_of_a_change_never_is()
    {
        var schema = new DbSchema { Kind = DbKind.PostgreSql, ServerVersion = "18", MajorVersion = 18, Schema = "shop" };
        schema.Tables.Add(Table("orders", ("id", "int4", false, null), ("name", "varchar", false, 100), ("total", "numeric", false, null), ("created_at", "timestamptz", false, null), ("updated_at", "timestamptz", false, null)));
        var report = ImportPlanner.Plan(new PlanInput("Sales", schema, null, null, null, new Dictionary<string, EarlierTable>(StringComparer.Ordinal)));
        var stamps = report.Table("orders")!.Columns.Where(c => c.Timestamp is not null).Select(c => c.Timestamp!).ToList();
        Assert.Equal(["createdAt", "updatedAt"], stamps.Select(t => t.As));

        // Before the owner answers, and after a yes to both.
        foreach (var answer in new bool?[] { null, true })
        {
            stamps.ForEach(t => t.Confirmed = answer);

            Assert.Equal(["total", "createdAt"], ImportPlanner.ListColumns(report, report.Entities.Single()));
        }
    }

    [Fact]
    public void A_list_is_sorted_by_the_dates_and_amounts_that_every_record_has()
    {
        var schema = new DbSchema { Kind = DbKind.PostgreSql, ServerVersion = "18", MajorVersion = 18, Schema = "shop" };
        schema.Tables.Add(Table("orders", ("id", "int4", false, null), ("name", "varchar", false, 100), ("due_on", "date", false, null), ("total", "numeric", false, null),
            ("discount", "numeric", true, null), ("created_at", "timestamptz", false, null)));

        var report = ImportPlanner.Plan(new PlanInput("Sales", schema, null, null, null, new Dictionary<string, EarlierTable>(StringComparer.Ordinal)));

        Assert.Equal(["name", "dueOn", "total", "createdAt"], report.Entities.Single().SortBy);
    }

    [Fact]
    public void A_list_can_be_sorted_by_a_column_that_may_be_empty_and_not_by_a_yes_or_no()
    {
        var schema = new DbSchema { Kind = DbKind.PostgreSql, ServerVersion = "18", MajorVersion = 18, Schema = "shop" };
        schema.Tables.Add(Table("orders", ("id", "int4", false, null), ("name", "varchar", false, 100), ("issued_on", "date", true, null), ("paid", "bool", true, null)));
        var earlier = new Dictionary<string, EarlierTable>(StringComparer.Ordinal);
        var first = ImportPlanner.Plan(new PlanInput("Sales", schema, null, null, null, earlier));
        Assert.DoesNotContain(first.Problems, static p => p.Contains("sortBy", StringComparison.Ordinal));
        first.Entities.Single().SortBy!.Add("issuedOn");

        var sorted = ImportPlanner.Plan(new PlanInput("Sales", schema, null, first, null, earlier));

        Assert.DoesNotContain(sorted.Problems, static p => p.Contains("sortBy", StringComparison.Ordinal));
        sorted.Entities.Single().SortBy!.Add("paid");
        first = sorted;
        var again = ImportPlanner.Plan(new PlanInput("Sales", schema, null, first, null, earlier));

        var problem = Assert.Single(again.Problems, static p => p.Contains("sortBy names paid, which cannot be sorted by", StringComparison.Ordinal));
        Assert.Contains(problem, ImportModel.Open(again));
        Assert.Equal(problem, Assert.Throws<ImportException>(() => ImportModel.Build(again)).Message);
    }

    [Fact]
    public void A_reference_to_a_record_over_two_tables_has_its_name_and_is_a_column_of_the_list()
    {
        var people = Table("people", ("id", "int4", false, null), ("name", "varchar", false, 100));
        var customers = Table("customers", ("person_id", "int4", false, null), ("credit", "numeric", false, null));
        customers.PrimaryKey.Clear();
        customers.PrimaryKey.Add("person_id");
        var orders = Table("orders", ("id", "int4", false, null), ("customer_id", "int4", false, null), ("total", "numeric", false, null));
        orders.ForeignKeys.Add(new DbForeignKey("orders_customer", ["customer_id"], "shop", "customers", ["person_id"]));
        var schema = new DbSchema { Kind = DbKind.PostgreSql, ServerVersion = "18", MajorVersion = 18, Schema = "shop" };
        schema.Tables.Add(people);
        schema.Tables.Add(customers);
        schema.Tables.Add(orders);
        schema.SharedKeys.Add(new DbSharedKey { Child = "customers", Parent = "people" });

        var report = ImportPlanner.Plan(new PlanInput("Sales", schema, null, null, null, new Dictionary<string, EarlierTable>(StringComparer.Ordinal)));

        var order = report.Entities.Single(static e => e.Root == "orders");
        Assert.Equal(["customerId", "total"], ImportPlanner.ListColumns(report, order));
        Assert.Contains("customerId", order.FilterBy!);
    }

    [Fact]
    public void A_module_with_nothing_to_generate_says_which_tables_another_one_holds()
    {
        var schema = new DbSchema { Kind = DbKind.PostgreSql, ServerVersion = "18", MajorVersion = 18, Schema = "shop" };
        schema.Tables.Add(Table("orders", ("id", "int4", false, null), ("name", "varchar", false, 100)));
        var earlier = new Dictionary<string, EarlierTable>(StringComparer.Ordinal) { ["orders"] = new EarlierTable("Sales", "Order", "id") };

        var report = ImportPlanner.Plan(new PlanInput("Stock", schema, null, null, null, earlier));

        Assert.Contains(ImportModel.Open(report), static line => line.Contains("the module Sales already holds orders", StringComparison.Ordinal));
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

    [Fact]
    public void A_reference_whose_table_is_imported_later_joins_a_list_of_filters_that_the_owner_keeps()
    {
        var customers = Table("customers", ("id", "int4", false, null), ("name", "varchar", false, 100));
        var places = Table("places", ("id", "int4", false, null), ("name", "varchar", false, 100));
        var orders = Table("orders", ("id", "int4", false, null), ("customer_id", "int4", false, null), ("place_id", "int4", false, null));
        orders.ForeignKeys.Add(new DbForeignKey("orders_customer", ["customer_id"], "shop", "customers", ["id"]));
        orders.ForeignKeys.Add(new DbForeignKey("orders_place", ["place_id"], "shop", "places", ["id"]));
        var schema = new DbSchema { Kind = DbKind.PostgreSql, ServerVersion = "18", MajorVersion = 18, Schema = "shop" };
        schema.Tables.Add(customers);
        schema.Tables.Add(places);
        schema.Tables.Add(orders);
        var earlier = new Dictionary<string, EarlierTable>(StringComparer.Ordinal);
        var first = ImportPlanner.Plan(new PlanInput("Sales", schema, ["customers", "orders"], null, null, earlier));
        Assert.Equal(["customerId"], first.Entities.Single(e => e.Root == "orders").FilterBy);

        var again = ImportPlanner.Plan(new PlanInput("Sales", schema, ["customers", "orders", "places"], first, null, earlier));
        var filters = again.Entities.Single(e => e.Root == "orders").FilterBy!;
        Assert.Equal(["customerId", "placeId"], filters.Order(StringComparer.Ordinal));

        // What the owner takes out of the list afterwards stays out.
        filters.Remove("placeId");
        var third = ImportPlanner.Plan(new PlanInput("Sales", schema, ["customers", "orders", "places"], again, null, earlier));
        Assert.Equal(["customerId"], third.Entities.Single(e => e.Root == "orders").FilterBy);
    }

    [Fact]
    public void A_search_takes_the_codes_and_numbers_of_the_list_and_never_a_number_of_a_person()
    {
        var people = Table("people", ("id", "int4", false, null), ("name", "varchar", false, 100), ("codigo_interno", "varchar", false, 20), ("tax_number", "varchar", false, 20), ("sigla", "varchar", false, 10), ("city", "varchar", false, 50), ("cpf", "varchar", false, 14));
        people.Uniques.Add(new DbUnique("people_sigla", ["sigla"], true));
        people.Uniques.Add(new DbUnique("people_cpf", ["cpf"], true));
        var schema = new DbSchema { Kind = DbKind.PostgreSql, ServerVersion = "18", MajorVersion = 18, Schema = "shop" };
        schema.Tables.Add(people);
        var report = ImportPlanner.Plan(new PlanInput("Sales", schema, null, null, null, new Dictionary<string, EarlierTable>(StringComparer.Ordinal)));
        var person = Assert.Single(report.Entities);
        person.Columns = ["codigoInterno", "taxNumber", "sigla", "city", "cpf"];

        Assert.Equal(["codigoInterno", "sigla"], ImportPlanner.SearchColumns(report, person));

        person.SearchBy = ["city", "name"];
        Assert.Equal(["city"], ImportPlanner.SearchColumns(report, person));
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

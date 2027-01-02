using System;
using System.Collections.Generic;
using System.Linq;
using Eolent.Cli.Db;

namespace Eolent.Cli.Tests;

public sealed class ImportLabelsTests
{
    private static readonly Dictionary<string, EarlierTable> None = new(StringComparer.Ordinal);

    [Fact]
    public void An_english_name_is_proposed_in_words_with_an_english_plural()
    {
        var schema = Schema(("order_lines", "unit_price"), ("order_lines", "product_sku"));

        var labels = ImportPlanner.Plan(new PlanInput("Sales", schema, null, null, null, None)).Labels!;

        Assert.Equal("en", labels.Language);
        var entity = Assert.Single(labels.Entities).Value;
        Assert.Equal(("Order line", "Order lines"), (entity.One, entity.Many));
        Assert.Equal("Unit price", labels.Fields["order_lines.unit_price"]);
        Assert.Equal("Product SKU", labels.Fields["order_lines.product_sku"]);
    }

    [Fact]
    public void Names_of_another_language_get_no_english_plural()
    {
        var schema = Schema(("fornecedor", "nome"), ("fornecedor", "valor_total"));

        var labels = ImportPlanner.Plan(new PlanInput("Sales", schema, null, null, null, None)).Labels!;

        Assert.Equal("other", labels.Language);
        var entity = Assert.Single(labels.Entities).Value;
        Assert.Equal(("Fornecedor", "Fornecedor"), (entity.One, entity.Many));
    }

    [Fact]
    public void What_the_other_application_calls_a_row_and_a_short_comment_are_proposed()
    {
        var schema = Schema(("vendas_itensvenda", "valor"), ("vendas_itensvenda", "nome"));
        schema.Tables[0].VerboseName = "itens venda";
        schema.Tables[0].Columns[1] = new DbColumn { Name = "valor", Type = "numeric", BaseType = "numeric", Comment = "Valor do item" };

        var labels = ImportPlanner.Plan(new PlanInput("Sales", schema, null, null, null, None)).Labels!;

        Assert.Equal("Itens venda", Assert.Single(labels.Entities).Value.One);
        Assert.Equal("Valor do item", labels.Fields["vendas_itensvenda.valor"]);
    }

    [Fact]
    public void A_label_that_the_owner_changed_stays_and_the_rest_is_proposed_anew()
    {
        var schema = Schema(("fornecedor", "nome"), ("fornecedor", "valor_total"));
        var first = ImportPlanner.Plan(new PlanInput("Sales", schema, null, null, null, None));
        var name = first.Entities.Single().Name;
        first.Labels!.Entities[name].One = "Fornecedor de itens";
        first.Labels.Entities[name].Many = "Fornecedores";
        first.Labels.Fields["fornecedor.nome"] = "Razão social";

        var again = ImportPlanner.Plan(new PlanInput("Sales", schema, null, first, null, None)).Labels!;

        Assert.Equal(("Fornecedor de itens", "Fornecedores"), (again.Entities[name].One, again.Entities[name].Many));
        Assert.Equal("Razão social", again.Fields["fornecedor.nome"]);
        Assert.Equal("Valor total", again.Fields["fornecedor.valor_total"]);
    }

    [Fact]
    public void A_label_that_would_end_a_text_of_the_screens_is_a_problem()
    {
        var schema = Schema(("orders", "name"));
        var first = ImportPlanner.Plan(new PlanInput("Sales", schema, null, null, null, None));
        first.Labels!.Fields["orders.name"] = "The \"name\"";

        var again = ImportPlanner.Plan(new PlanInput("Sales", schema, null, first, null, None));

        Assert.Contains(again.Problems, static p => p.StartsWith("labels, orders.name:", StringComparison.Ordinal));
    }

    private static DbSchema Schema(params (string Table, string Column)[] columns)
    {
        var schema = new DbSchema { Kind = DbKind.PostgreSql, ServerVersion = "18", MajorVersion = 18, Schema = "shop" };
        foreach (var group in columns.GroupBy(static c => c.Table))
        {
            var table = new DbTable { Name = group.Key };
            table.Columns.Add(new DbColumn { Name = "id", Type = "integer", BaseType = "int4" });
            foreach (var (_, column) in group)
            {
                table.Columns.Add(new DbColumn { Name = column, Type = "varchar(100)", BaseType = "varchar", Length = 100 });
            }

            table.PrimaryKey.Add("id");
            schema.Tables.Add(table);
        }

        return schema;
    }
}

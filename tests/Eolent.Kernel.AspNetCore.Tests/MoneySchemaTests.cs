using System.Linq;
using System.Text.Json.Nodes;
using Eolent.Kernel.Monetary;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>Money in the generated description: the shape the converters write.</summary>
public sealed class MoneySchemaTests
{
    private sealed record Invoice(Money Total, Currency Currency, Money? Paid);

    [Fact]
    public void Money_is_described_as_a_string_amount_and_a_currency_code()
    {
        var schema = (JsonObject)OpenApiDocument.SchemaOf(typeof(Invoice));
        var properties = (JsonObject)schema["properties"]!;

        var total = (JsonObject)properties["total"]!;
        Assert.Equal("object", total["type"]!.GetValue<string>());
        Assert.Equal("string", total["properties"]!["amount"]!["type"]!.GetValue<string>());
        Assert.Equal("^[A-Z]{3}$", total["properties"]!["currency"]!["pattern"]!.GetValue<string>());
        Assert.Equal(["amount", "currency"], total["required"]!.AsArray().Select(static n => n!.GetValue<string>()));

        // A nullable money is described like money (and is optional in the schema's required list).
        var paid = (JsonObject)properties["paid"]!;
        Assert.Equal("object", paid["type"]!.GetValue<string>());
        Assert.Equal("string", paid["properties"]!["amount"]!["type"]!.GetValue<string>());

        var currency = (JsonObject)properties["currency"]!;
        Assert.Equal("string", currency["type"]!.GetValue<string>());
        Assert.Equal("^[A-Z]{3}$", currency["pattern"]!.GetValue<string>());
    }
}

using System;
using System.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>A query parameter that a handler reads itself is declared on its operation, so the description lists it.</summary>
public sealed class QueryParameterTests
{
    [Fact]
    public void A_declared_parameter_is_in_the_metadata_of_the_endpoint()
    {
        var builder = WebApplication.CreateBuilder();
        using var app = builder.Build();
        app.MapGet("/x", () => "ok").WithQueryParameter("includeDeactivated", "boolean", "true adds the deactivated ones.").WithQueryParameter("asOf", "string", "A day.");

        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(static source => source.Endpoints).Single();
        var declared = endpoint.Metadata.GetOrderedMetadata<EolentQueryParameterAttribute>().Select(static p => (p.Name, p.Type)).ToList();

        Assert.Equal([("includeDeactivated", "boolean"), ("asOf", "string")], declared);
    }

    [Theory]
    [InlineData("date")]
    [InlineData("array")]
    public void A_type_that_json_schema_scalars_do_not_have_is_refused(string type)
    {
        var builder = WebApplication.CreateBuilder();
        using var app = builder.Build();

        Assert.Throws<ArgumentException>(() => app.MapGet("/x", () => "ok").WithQueryParameter("p", type, "d"));
    }
}

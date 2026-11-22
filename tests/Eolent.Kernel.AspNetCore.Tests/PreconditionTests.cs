using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Microsoft.AspNetCore.Http;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary><c>If-Match</c> and <c>ETag</c> at the HTTP edge (spec/api-conventions.md section 7).</summary>
public sealed class PreconditionTests
{
    private sealed class Thing : IVersioned
    {
        public string Version { get; set; } = "v1";
    }

    private static HttpRequest Request(params string[] ifMatch)
    {
        var context = new DefaultHttpContext();
        if (ifMatch.Length > 0)
        {
            context.Request.Headers.IfMatch = ifMatch;
        }

        return context.Request;
    }

    [Fact]
    public void No_If_Match_is_428()
    {
        var error = Assert.Throws<EolentException>(() => Request().CheckIfMatch(new Thing()));
        Assert.Equal((428, "Eolent.PreconditionRequired"), (error.Status, error.Code));
    }

    [Fact]
    public void An_empty_If_Match_is_428()
    {
        var error = Assert.Throws<EolentException>(() => Request(" ").CheckIfMatch(new Thing()));
        Assert.Equal(428, error.Status);
    }

    [Theory]
    [InlineData("\"v0\"")]
    [InlineData("W/\"v1\"")]
    [InlineData("v1")]
    [InlineData("\"V1\"")]
    [InlineData("\"v1\"x")]
    public void A_header_that_is_not_the_current_strong_tag_is_412(string header)
    {
        var error = Assert.Throws<EolentException>(() => Request(header).CheckIfMatch(new Thing()));
        Assert.Equal((412, "Eolent.PreconditionFailed"), (error.Status, error.Code));
    }

    [Theory]
    [InlineData("\"v1\"")]
    [InlineData("*")]
    [InlineData("\"other\", \"v1\"")]
    public void The_current_strong_tag_a_list_that_contains_it_and_the_star_match(string header)
    {
        Request(header).CheckIfMatch(new Thing());
    }

    [Fact]
    public void The_ETag_is_the_version_in_double_quotes()
    {
        var thing = new Thing { Version = "abc123" };
        Assert.Equal("\"abc123\"", EolentPreconditions.ETagOf(thing));
        var response = new DefaultHttpContext().Response;
        response.SetETag(thing);
        Assert.Equal("\"abc123\"", response.Headers.ETag.ToString());
    }
}

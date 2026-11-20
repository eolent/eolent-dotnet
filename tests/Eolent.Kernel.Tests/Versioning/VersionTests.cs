using Eolent.Kernel.Versioning;

namespace Eolent.Kernel.Tests.Versioning;

public sealed class VersionTests
{
    [Theory]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1")]
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha.beta")]
    [InlineData("1.0.0-alpha.beta", "1.0.0-beta")]
    [InlineData("1.0.0-beta.2", "1.0.0-beta.11")]
    [InlineData("1.0.0-rc.1", "1.0.0")]
    [InlineData("0.1.0-alpha.0", "0.1.0")]
    [InlineData("0.9.9", "0.10.0")]
    public void Precedence_follows_semver_item_11(string lower, string higher)
    {
        Assert.True(SemanticVersion.Parse(lower) < SemanticVersion.Parse(higher));
        Assert.True(SemanticVersion.Parse(higher) > SemanticVersion.Parse(lower));
    }

    [Fact]
    public void Numbers_beyond_a_long_are_valid()
    {
        Assert.True(SemanticVersion.Parse("99999999999999999999.0.0") > SemanticVersion.Parse("1.0.0"));
    }

    [Fact]
    public void Build_metadata_is_ignored_when_comparing()
    {
        Assert.Equal(SemanticVersion.Parse("1.0.0+a"), SemanticVersion.Parse("1.0.0+b"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1.0")]
    [InlineData("01.0.0")]
    [InlineData("1.0.0-")]
    [InlineData("1.0.0-01")]
    [InlineData("1.0.0-a..b")]
    [InlineData("1.0.0+")]
    [InlineData("v1.0.0")]
    public void Malformed_versions_are_rejected(string text)
    {
        Assert.False(SemanticVersion.TryParse(text, out _));
    }

    [Theory]
    [InlineData(">=0.1.0 <1.0.0", "0.1.0", true)]
    [InlineData(">=0.1.0 <1.0.0", "0.9.9", true)]
    [InlineData(">=0.1.0 <1.0.0", "1.0.0", false)]
    [InlineData(">=0.1.0 <1.0.0", "0.0.9", false)]
    [InlineData(">=0.1.0 <1.0.0", "0.1.0-alpha.0", false)]
    [InlineData(">=0.1.0-alpha.0 <1.0.0", "0.1.0-alpha.0", true)]
    [InlineData("=1.2.3", "1.2.3", true)]
    [InlineData("1.2.3", "1.2.4", false)]
    [InlineData(">1.0.0", "1.0.0", false)]
    [InlineData("<=1.0.0", "1.0.0", true)]
    [InlineData("<1.0.0 || >=2.0.0", "2.5.0", true)]
    [InlineData("<1.0.0 || >=2.0.0", "1.5.0", false)]
    public void Range_matching(string range, string version, bool expected)
    {
        Assert.Equal(expected, VersionRange.Parse(range).IsSatisfiedBy(SemanticVersion.Parse(version)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(">=")]
    [InlineData("~1.0.0")]
    [InlineData("^1.0.0")]
    [InlineData("1.x")]
    [InlineData(">=1.0.0 ||")]
    public void Malformed_ranges_are_rejected(string text)
    {
        Assert.False(VersionRange.TryParse(text, out _));
    }
}

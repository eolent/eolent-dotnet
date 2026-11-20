using System;
using System.Linq;
using Eolent.Kernel.Identifiers;

namespace Eolent.Kernel.Tests.Identifiers;

public sealed class IdGeneratorTests
{
    [Fact]
    public void Ids_are_version_7_and_sort_by_creation_time()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.Zero));
        var generator = new GuidV7IdGenerator(time);

        var ids = Enumerable.Range(0, 5).Select(_ => { time.Advance(TimeSpan.FromMilliseconds(5)); return generator.NewId(); }).ToList();

        Assert.All(ids, id => Assert.Equal(7, id.Version));
        Assert.Equal(ids, [.. ids.OrderBy(static id => id.ToString("D", System.Globalization.CultureInfo.InvariantCulture), StringComparer.Ordinal)]);
        Assert.Equal(5, ids.Distinct().Count());
    }

    [Fact]
    public void Ids_in_the_same_millisecond_are_still_unique()
    {
        var generator = new GuidV7IdGenerator(new ManualTime(DateTimeOffset.UnixEpoch.AddDays(20000)));

        Assert.Equal(1000, Enumerable.Range(0, 1000).Select(_ => generator.NewId()).Distinct().Count());
    }
}

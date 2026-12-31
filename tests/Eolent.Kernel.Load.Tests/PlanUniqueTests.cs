using System;

namespace Eolent.Kernel.Load.Tests;

public class PlanUniqueTests
{
    private enum Stage
    {
        Open,
        Done,
    }

    private static readonly DateTime Moment = new(2024, 3, 5, 10, 30, 0, DateTimeKind.Unspecified);

    // A value of the old data as it is bound, and the same value as a record holds it.
    public static TheoryData<string, object> Values => new()
    {
        { "true", true },
        { "2024-03-05T10:30:00Z", Moment },
        { "2024-03-05T10:30:00Z", DateTime.SpecifyKind(Moment, DateTimeKind.Utc) },
        { "2024-03-05T10:30:00Z", new DateTimeOffset(2024, 3, 5, 12, 30, 0, TimeSpan.FromHours(2)) },
        { "2024-03-05", new DateOnly(2024, 3, 5) },
        { "done", Stage.Done },
        { "1", Stage.Done },
        { "1.5", 1.50m },
        { "7", (short)7 },
        { "7", (byte)7 },
        { "7", 7L },
        { "0.1", 0.1d },
        { "0.1", 0.1f },
        { "0F8FAD5B-D9CB-469F-A165-70867728950E", new Guid("0f8fad5b-d9cb-469f-a165-70867728950e") },
        { "AQID", new byte[] { 1, 2, 3 } },
        { " text ", "text" },
    };

    [Theory]
    [MemberData(nameof(Values))]
    public void A_value_of_the_old_data_and_of_a_record_have_one_form(string old, object held)
        => Assert.Equal(PlanUnique.Canonical(held), PlanUnique.Canonical(old, held.GetType()));

    [Fact]
    public void Only_the_parts_of_a_column_that_compares_without_case_are_written_in_one_case()
    {
        Assert.Equal(PlanUnique.Key(["AB", "Cd"], null, [true, false]), PlanUnique.Key(["ab", "Cd"], null, [true, false]));
        Assert.NotEqual(PlanUnique.Key(["ab", "Cd"], null, [true, false]), PlanUnique.Key(["ab", "cd"], null, [true, false]));
        Assert.True(PlanUnique.IgnoresCase(null));
        Assert.True(PlanUnique.IgnoresCase("Latin1_General_100_CI_AS"));
        Assert.False(PlanUnique.IgnoresCase("Latin1_General_100_BIN2"));
    }
}

using System;
using System.Data.Common;
using System.IO;
using System.Threading.Tasks;

namespace Eolent.Kernel.Load.Tests;

public class CouldNotStartTests
{
    private sealed class DatabaseRefusal : DbException
    {
        public DatabaseRefusal()
            : base("duplicate key value: (name)=(Novakova)")
        {
        }

        public override string SqlState => "23505";
    }

    // As SQL Server's driver does: an empty state and a number.
    private sealed class NumberedRefusal : DbException
    {
        public override string SqlState => string.Empty;

        public int Number { get; } = 208;
    }

    public static TheoryData<Exception> OfTheDatabase => new()
    {
        Thrown(new DatabaseRefusal()),
        Thrown(new InvalidOperationException("A transient failure: (name)=(Novakova)", Thrown(new DatabaseRefusal()))),
        Thrown(new AggregateException("Several: Novakova", Thrown(new InvalidOperationException("first")), Thrown(new DatabaseRefusal()))),
        Thrown(new FormatException("The value Novakova is not a number.")),
    };

    [Theory]
    [MemberData(nameof(OfTheDatabase))]
    public async Task Only_an_error_of_the_setup_keeps_its_message(Exception exception)
    {
        foreach (string[] args in new[] { new[] { "run" }, ["run", "--verbose"], ["run", "--json", "--verbose"] })
        {
            var output = new StringWriter();

            Assert.Equal(1, await LoadCommandLine.CouldNotStartAsync(exception, args, new LoadTerminal { Output = output }));

            Assert.Contains("The load program could not start: " + exception.GetType().Name, output.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("Novakova", output.ToString(), StringComparison.Ordinal);
            Assert.Equal(args.Length > 1, output.ToString().Contains("   at ", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_setting_that_is_missing_is_named()
    {
        var output = new StringWriter();

        await LoadCommandLine.CouldNotStartAsync(new InvalidOperationException("Set APP_CONNECTION to the database of the application."), ["plan"], new LoadTerminal { Output = output });

        Assert.Contains("Set APP_CONNECTION", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_state_leaves_the_number_to_say_what_happened()
    {
        var output = new StringWriter();

        await LoadCommandLine.CouldNotStartAsync(new NumberedRefusal(), ["run"], new LoadTerminal { Output = output });

        Assert.Contains("NumberedRefusal 208.", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("eolent migrations apply", output.ToString(), StringComparison.Ordinal);
    }

    private static T Thrown<T>(T exception)
        where T : Exception
    {
        try
        {
            throw exception;
        }
        catch (T thrown)
        {
            return thrown;
        }
    }
}

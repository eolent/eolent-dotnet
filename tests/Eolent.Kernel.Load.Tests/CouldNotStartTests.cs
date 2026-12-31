using System;
using System.Data.Common;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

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
        // As EF and a dictionary name a key, with no database behind.
        Thrown(new InvalidOperationException("The instance of entity type 'Customer' cannot be tracked because another instance with the key value '{Name: Novakova}' is already being tracked.")),
        Thrown(new ArgumentException("An item with the same key has already been added. Key: Novakova")),
        Thrown(new AggregateException("Some services are not able to be constructed", new InvalidOperationException("Error while validating the service descriptor: Novakova", new ArgumentException("Novakova")))),
    };

    public static TheoryData<Exception> OfTheSetup => new()
    {
        Thrown(new InvalidOperationException("Set APP_CONNECTION to the database of the application.")),
        Thrown(new InvalidOperationException("Unable to resolve service for type 'IClock' while attempting to activate 'Writer'.")),
        Thrown(new OptionsValidationException("App", typeof(object), ["App:Name is required."])),
        Thrown(new AggregateException(
            "Some services are not able to be constructed",
            new InvalidOperationException("Error while validating the service descriptor 'Writer': Unable to resolve", new InvalidOperationException("Unable to resolve service for type 'IClock'.")))),
    };

    [Theory]
    [MemberData(nameof(OfTheSetup))]
    public async Task An_error_of_the_setup_says_its_message(Exception exception)
    {
        var output = new StringWriter();

        await LoadCommandLine.CouldNotStartAsync(exception, ["plan"], new LoadTerminal { Output = output });

        Assert.Contains("The load program could not start: " + exception.Message, output.ToString(), StringComparison.Ordinal);
    }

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

    [Fact]
    public async Task An_old_database_that_cannot_be_read_still_says_where()
    {
        var source = new PostgreSqlLoadSource("Host=127.0.0.1;Port=1;Username=old;Password=old;Database=old;Timeout=3;Pooling=false");

        var failed = await Assert.ThrowsAsync<LoadFailedException>(() => source.OpenAsync(default));

        Assert.Contains("   at ", failed.Trace, StringComparison.Ordinal);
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

using System;
using Eolent.Cli.Db;

namespace Eolent.Cli.Tests;

/// <summary>The parts of <c>eolent db import</c> that need no database: the names it makes and what its messages may say.</summary>
public sealed class DbImportTextTests
{
    [Theory]
    [InlineData("warehouses", "warehouse")]
    [InlineData("houses", "house")]
    [InlineData("causes", "cause")]
    [InlineData("statuses", "status")]
    [InlineData("buses", "bus")]
    [InlineData("addresses", "address")]
    [InlineData("boxes", "box")]
    [InlineData("branches", "branch")]
    [InlineData("companies", "company")]
    [InlineData("invoices", "invoice")]
    [InlineData("status", "status")]
    [InlineData("basis", "basis")]
    public void A_plural_table_name_becomes_the_singular(string plural, string singular)
        => Assert.Equal(singular, Naming.Singular(plural));

    [Theory]
    [InlineData("Host=db.example.com;Username=shop;Password=\"p;q=r\"", "login p;q=r refused at db.example.com", "p;q=r")]
    [InlineData("Host=db.example.com;Username=shop;Password='it''s;me'", "login it's;me refused", "it's;me")]
    [InlineData("Server=db.example.com,1433;User Id=shop;Pwd=7x", "refused: 7x", "7x")]
    [InlineData("Host=db.example.com;Password=longer-secret", "refused: LONGER-SECRET", "LONGER-SECRET")]
    [InlineData("not a connection string;longer-secret", "refused: longer-secret", "longer-secret")]
    [InlineData("not a connection string;Password=7x", "refused: 7x", "7x")]
    public void A_message_never_holds_a_secret_of_the_connection_string(string connection, string message, string secret)
    {
        var text = CliApp.Scrub(message, connection);

        Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        Assert.DoesNotContain("db.example.com", text, StringComparison.Ordinal);
        Assert.Contains("***", text, StringComparison.Ordinal);
    }

    // Also a password of one or two characters in a string that does not parse, where it is not a word of its own.
    [Theory]
    [InlineData("not a connection string;Password=7x")]
    [InlineData("Password=\"7x")]
    [InlineData("junk Password=7x Host=db")]
    [InlineData("Password=7x Host=db")]
    [InlineData("password = '7x';junk")]
    [InlineData("postgresql://shop:7x@db.example.com/shop")]
    [InlineData("Server=a;Pwd=7x;junk")]
    public void A_short_password_goes_also_from_a_string_that_does_not_parse(string connection)
        => Assert.DoesNotContain("7x", CliApp.Scrub("refused: 7x, key97x", connection), StringComparison.Ordinal);

    [Theory]
    // A comma separates hosts; in a password it is a character like any other, so the letter before it stays in the words.
    [InlineData("Host=server-one;Username=reader;Password=a,qz")]
    [InlineData("Host=server-one;Username=reader;Password=\"a,qz\"")]
    public void A_password_with_a_comma_goes_as_a_whole(string connection)
        => Assert.Equal("the table may not be read: ***", CliApp.Scrub("the table may not be read: a,qz", connection));

    [Theory]
    [InlineData("Host=db;Database=s1;Username=al")]
    [InlineData("Server=db;Database=s1;User Id=al;Password=x")]
    public void A_short_host_user_or_database_is_removed_as_a_whole_word(string connection)
        => Assert.Equal(
            "no entry for host ***, user \"***\", database *** (***:5432): all details",
            CliApp.Scrub("no entry for host db, user \"al\", database s1 (db:5432): all details", connection));

    [Theory]
    [InlineData("owner")]
    [InlineData("OwnerId")]
    [InlineData("created_by")]
    [InlineData("createdby")]
    [InlineData("assigned_to")]
    [InlineData("assignee")]
    [InlineData("sales_rep")]
    [InlineData("agent")]
    [InlineData("approver")]
    public void A_column_that_says_who_did_something_is_not_read_for_codes(string column)
        => Assert.True(Sensitive.LooksPersonalOrSecret(column));

    [Fact]
    public void The_commands_own_words_keep_the_name_of_the_database_unless_it_is_also_a_password()
    {
        Assert.Equal(
            "import/Shop.changes.md of shop at *** with ***",
            CliApp.Scrub("import/Shop.changes.md of shop at db.example.com with longer-secret", "Host=db.example.com;Database=shop;Username=al;Password=longer-secret", keepDatabase: true));
        Assert.Equal("refused: ***", CliApp.Scrub("refused: longer-secret", "Server=db.example.com;Initial Catalog=longer-secret;User Id=al;Password=longer-secret", keepDatabase: true));
    }

    [Theory]
    [InlineData("Host=db.example.com;Database=shop;Username=shop;Password=longer-secret")]
    [InlineData("Server=db.example.com;Initial Catalog=shop;User Id=shop;Password=longer-secret")]
    public void A_user_of_the_databases_name_is_taken_out_of_the_commands_own_words(string connection)
        => Assert.Equal("refused: ***", CliApp.Scrub("refused: shop", connection, keepDatabase: true));
}

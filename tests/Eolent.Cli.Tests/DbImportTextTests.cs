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
}

using System;
using System.Linq;
using System.Threading.Tasks;
using Eolent.DbImport.Contract;
using Npgsql;

namespace Eolent.Kernel.Data.PostgreSql.Tests;

[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlDbImportTests(PostgreSqlFixture fixture) : DbImportContract
{
    private static readonly string[] DjangoOwn = ["django_migrations", "django_content_type", "django_session", "auth_user"];

    internal override Task<ImportDatabase> EmptyDatabaseAsync()
        => Task.FromResult(new ImportDatabase("postgresql", fixture.EmptyConnectionString(Guid.NewGuid().ToString("N")), "shop", () => new NpgsqlConnection(), []));

    [Fact]
    public async Task A_Django_schema_has_its_own_tables_left_out_and_its_inheritance_as_parts()
    {
        var database = await EmptyDatabaseAsync() with { Schema = "public" };
        await database.ExecuteAsync(Script("DjangoShape.postgresql.sql"));
        using var folder = new ImportFolder();

        await folder.ImportAsync(database);

        var report = folder.Report();
        Assert.True(report.Django);
        Assert.All(DjangoOwn, t => Assert.Equal("Django's own table", report.Table(t)!.Reason));
        Assert.Equal(["Address", "Client", "Vendor", "Party"], report.Entities.Select(e => e.Name).ToArray());
        var client = report.Entities.Single(e => e.Name == "Client");
        Assert.Equal(("directory_party", "directory_client"), (client.Root, client.RequiredParts.Single()));
        Assert.Equal(["directory_individual:partyType:IN", "directory_organisation:partyType:OR"], client.OptionalParts.Select(p => $"{p.Table}:{p.ChosenBy}:{p.Value}").ToArray());
        var party = report.Table("directory_party")!;
        Assert.Equal("skip", party.Columns.Single(c => c.Column == "owner_id").Use);
        Assert.Equal("secret", report.Table("directory_client")!.Columns.Single(c => c.Column == "api_token").Use);
        Assert.Equal("partyId", report.Table("directory_address")!.Columns.Single(c => c.Column == "party_id_id").Property);
        Assert.Equal("updatedAt", party.Columns.Single(c => c.Column == "date_modified").Timestamp!.As);
        Assert.Contains(report.Risks, r => r.Contains("dumpdata", StringComparison.Ordinal));
        Assert.DoesNotContain("directory_client\".\"api_token", string.Concat(report.Grants), StringComparison.Ordinal);

        // What is known of Django is answered; the owner's answer wins over it in a repeat, and what is not known stays open.
        Assert.Equal(["insertsWithoutColumnList:safe", "ormDropsUnknownColumns:safe", "copiesByPosition:", "triggers:"], report.Compatibility.Select(q => $"{q.Id}:{q.Answer}").ToArray());
        folder.Change(r => r.Compatibility[0].Answer = "breaks");
        await folder.ImportAsync(database);
        report = folder.Report();
        Assert.Equal(("breaks", null), (report.Compatibility[0].Answer, report.Compatibility[0].Why));
        Assert.NotNull(report.Compatibility[1].Why);
    }
}

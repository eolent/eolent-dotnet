using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Load;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Eolent.Kernel.Data.PostgreSql.Tests;

/// <summary>The load of old data (spec/load.md) into PostgreSQL, and the reader of an old PostgreSQL database.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlLoadTests(PostgreSqlFixture fixture) : LoadContract.LoadContract
{
    private const string Schema = """
        CREATE TABLE clients (id int PRIMARY KEY, code text, first text, last text, password_hash text);
        CREATE TABLE client_details (client_id int, note text);
        CREATE TABLE bills (id int PRIMARY KEY, client_id int, no text, net numeric(12,2), tax numeric(30,4), issued date, paid timestamp, state char(1), api_key text);
        INSERT INTO clients SELECT i, 'C' || i, 'Jana', 'Novakova-' || i, 'SECRET-HASH' FROM generate_series(1, 6) i;
        INSERT INTO client_details VALUES (1, 'first note'), (2, 'one'), (2, 'two');
        INSERT INTO bills SELECT i, 1, 'INV-' || i, 10.5, 0, DATE '2024-03-05', TIMESTAMP '2024-03-06 10:00:00', CASE WHEN i = 3 THEN 'X' ELSE 'I' END, 'k' FROM generate_series(1, 4) i;
        UPDATE bills SET tax = 'NaN' WHERE id = 4;
        """;

    private const string OldMapping = """
        { "mappingVersion": "1", "source": "oldshop", "timeZone": "America/Sao_Paulo",
          "secretColumns": ["clients.password_hash"],
          "entities": [
            { "target": "Sales.Customer", "from": "clients", "key": ["id"],
              "join": [{ "table": "client_details", "column": "client_id", "equals": "id" }],
              "fields": { "code": { "column": "code" }, "name": { "join": ["first", "last"] }, "note": { "column": "client_details.note" } } },
            { "target": "Sales.Invoice", "from": "bills", "key": ["id"],
              "where": [{ "column": "state", "equals": "I" }],
              "fields": { "customerId": { "ref": "Sales.Customer", "column": "client_id" }, "number": { "column": "no" }, "total": { "sum": ["net", "tax"] },
                          "issuedOn": { "column": "issued" }, "paidAt": { "column": "paid" } } }
          ] }
        """;

    protected override string NewDatabase() => fixture.EmptyConnectionString(Guid.NewGuid().ToString("N"));

    protected override void UseProvider(DbContextOptionsBuilder builder, string connectionString) => builder.UseEolentPostgreSql(connectionString);

    // A batch is first written without a savepoint per row. What PostgreSQL checks only at the commit fails that commit, and the pass that follows must still find the row: a unique rule, a reference and a
    // trigger of the owner's database, each deferred.
    [Fact]
    public async Task A_rule_that_is_checked_only_at_the_commit_rejects_its_row_alone()
    {
        await using var host = await HostAsync();
        await ReadAsync(host, TenantA, static db => db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "Customers" ADD CONSTRAINT customer_name_once UNIQUE ("Name") DEFERRABLE INITIALLY DEFERRED;
            CREATE TABLE allowed_codes (code text PRIMARY KEY);
            INSERT INTO allowed_codes SELECT 'C00' || i FROM generate_series(1, 8) i WHERE i <> 4;
            ALTER TABLE "Customers" ADD CONSTRAINT customer_code_allowed FOREIGN KEY ("Code") REFERENCES allowed_codes (code) DEFERRABLE INITIALLY DEFERRED;
            CREATE FUNCTION refuse_customer() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW."Code" = 'C006' THEN RAISE EXCEPTION 'refused'; END IF; RETURN NULL; END $$;
            CREATE CONSTRAINT TRIGGER customer_checked AFTER INSERT ON "Customers" DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION refuse_customer();
            """));
        var clients = Clients(8);
        clients[1]["last"] = clients[0]["last"];
        Write("clients", clients);
        Write("bills", []);

        var result = await RunAsync(host);

        Assert.Equal(
            [
                "oldshop:clients:2 Eolent.Validation.Duplicate",
                "oldshop:clients:4 Eolent.Validation.Invalid",
                "oldshop:clients:6 Eolent.Validation.Invalid",
            ],
            result.Rejected.Select(static r => $"{r.LegacyId} {r.Code}").Order(StringComparer.Ordinal));
        var rows = await RowsAsync(host);
        Assert.Equal((5, 5), (rows["Customers"], rows["eolent_load_map"]));
    }

    // Nothing unless build/measure-load.sh asks: time and memory of the commands over a large old database.
    [Fact]
    public async Task A_large_load_is_measured_when_asked_for()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("EOLENT_MEASURE_ROWS"), out var invoices))
        {
            return;
        }

        var output = Environment.GetEnvironmentVariable("EOLENT_MEASURE_OUTPUT")!;
        var customers = Math.Max(1, invoices / 10);
        var old = NewDatabase();
        await ExecuteAsync(old, string.Create(CultureInfo.InvariantCulture, $"""
            CREATE TABLE staff (id int PRIMARY KEY, email text);
            CREATE TABLE clients (id int PRIMARY KEY, code text, first text, last text, seller int);
            CREATE TABLE bills (id int PRIMARY KEY, client_id int, no text, total numeric(12,2), issued date, paid timestamp, seller int);
            INSERT INTO staff SELECT i, 'user' || i || '@example.com' FROM generate_series(1, {MeasuredUsers}) i;
            INSERT INTO clients SELECT i, 'C' || lpad(i::text, 8, '0'), 'Jana', 'Novakova-' || CASE WHEN i % 1000 = 0 THEN i - 1 ELSE i END, 1 + i % {MeasuredUsers} FROM generate_series(1, {customers}) i;
            INSERT INTO bills SELECT i, 1 + i % {customers}, 'INV-' || i, (i % 9000) + 0.50, DATE '2020-01-01' + i % 1800, CASE WHEN i % 5 <> 0 THEN DATE '2020-01-15' + i % 1800 + TIME '10:00' END, 1 + i % {MeasuredUsers} FROM generate_series(1, {invoices}) i;
            ANALYZE;
            """));
        System.IO.File.AppendAllText(output, string.Create(CultureInfo.InvariantCulture, $"{customers} customers, {invoices} invoices\n"));
        await MeasureAsync(new PostgreSqlLoadSource(old), line => System.IO.File.AppendAllText(output, line + "\n"));
    }

    private async Task<string> OldDatabaseAsync()
    {
        var connection = NewDatabase();
        await ExecuteAsync(connection, Schema);
        return connection;
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static string WithQuery(string query) => OldMapping.Replace("\"from\": \"clients\",", "\"from\": \"clients\", \"query\": \"" + query + "\",", StringComparison.Ordinal);

    [Fact]
    public async Task A_run_reads_the_old_database_with_joins_and_conditions_and_rejects_what_it_cannot_read_truthfully()
    {
        var old = await OldDatabaseAsync();
        await using var host = await HostAsync();

        var result = await RunAsync(host, mapping: OldMapping, source: new PostgreSqlLoadSource(old));

        Assert.Equal(
            ["Sales.Customer oldshop:clients:2 - Eolent.Validation.Duplicate", "Sales.Invoice oldshop:bills:4 total Eolent.Validation.Invalid"],
            result.Rejected.Select(static r => $"{r.Entity} {r.LegacyId} {r.Field ?? "-"} {r.Code}").Order(StringComparer.Ordinal));
        // Two rows of the joined table for client 2; bill 3 is left out.
        Assert.Equal((7, 5, 2), (result.Entries[0].Read, result.Entries[0].Created, result.Entries[0].Rejected));
        Assert.Equal((4, 2, 1, 1), (result.Entries[1].Read, result.Entries[1].Created, result.Entries[1].LeftOut, result.Entries[1].Rejected));
        Assert.True(result.SourceUserCanWrite);
        var (note, paid) = await ReadAsync(host, TenantA, async db => (
            await db.Customers.Where(c => c.Code == "C1").Select(c => c.Note).SingleAsync(),
            await db.Invoices.Where(i => i.Number == "INV-1").Select(i => i.PaidAt).SingleAsync()));
        Assert.Equal("first note", note);
        Assert.Equal(new DateTimeOffset(2024, 3, 6, 13, 0, 0, TimeSpan.Zero), paid);
    }

    [Fact]
    public async Task A_json_field_is_loaded_from_columns_of_the_types_jsonb_and_json()
    {
        var old = await OldDatabaseAsync();
        await ExecuteAsync(old, """
            ALTER TABLE clients ADD data jsonb, ADD extra json;
            UPDATE clients SET data = '{"colour": "red", "sizes": [1, 2], "note": null}' WHERE id = 1;
            UPDATE clients SET data = '[1]' WHERE id = 3;
            UPDATE clients SET extra = '{ "colour" : "blue" }' WHERE id = 4;
            """);
        await using var host = await HostAsync();
        var mapping = OldMapping.Replace("\"name\": { \"join\": [\"first\", \"last\"] },", "\"name\": { \"join\": [\"first\", \"last\"] }, \"profile\": { \"first\": [\"data\", \"extra\"] },", StringComparison.Ordinal);

        var result = await RunAsync(host, mapping: mapping, source: new PostgreSqlLoadSource(old));

        Assert.Contains(result.Rejected, static r => (r.LegacyId, r.Field, r.Code) == ("oldshop:clients:3", "profile", "Eolent.Validation.Invalid"));
        var stored = await ReadAsync(host, TenantA, static db => db.Customers.Where(static c => c.Code == "C1" || c.Code == "C4" || c.Code == "C5").OrderBy(static c => c.Code).Select(static c => c.Profile).ToListAsync());
        Assert.Equal(["colour", "note", "sizes"], JsonDocument.Parse(stored[0]!.Text).RootElement.EnumerateObject().Select(static p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("""{"colour":"blue"}""", stored[1]!.Text);
        Assert.Null(stored[2]);
    }

    [Fact]
    public async Task The_whole_run_reads_one_snapshot()
    {
        var old = await OldDatabaseAsync();
        await using var host = await HostAsync();
        var changed = false;
        host.Switches.Before = async _ =>
        {
            // While the customers are loaded, the old application goes on writing.
            if (!changed)
            {
                changed = true;
                await ExecuteAsync(old, "INSERT INTO bills (id, client_id, no, net, tax, issued, state) VALUES (9, 1, 'INV-9', 1, 0, DATE '2024-03-05', 'I')");
            }
        };

        var result = await RunAsync(host, mapping: OldMapping, source: new PostgreSqlLoadSource(old));

        Assert.True(changed);
        Assert.Equal(4, result.Entries[1].Read);
    }

    [Theory]
    // PostgreSQL takes a writing WITH only at the top of a statement, and the query is read as a part of one.
    [InlineData("WITH gone AS (DELETE FROM clients RETURNING *) SELECT * FROM gone", "0A000")]
    // The transaction cannot be made writable once it has read.
    [InlineData("SELECT id, code, first, last, set_config('transaction_read_only', 'off', true) AS x FROM clients", "25001")]
    public async Task A_query_that_writes_is_refused(string query, string state)
    {
        var old = await OldDatabaseAsync();
        await using var host = await HostAsync();

        var failure = await Assert.ThrowsAsync<LoadFailedException>(() => RunAsync(host, mapping: WithQuery(query), source: new PostgreSqlLoadSource(old)));

        Assert.Contains(state, failure.Message, StringComparison.Ordinal);
        await using var connection = new NpgsqlConnection(old);
        await connection.OpenAsync();
        await using var count = new NpgsqlCommand("SELECT count(*) FROM clients", connection);
        Assert.Equal(6L, await count.ExecuteScalarAsync());
    }

    [Fact]
    public async Task A_function_that_writes_is_refused_by_the_read_only_transaction()
    {
        var old = await OldDatabaseAsync();
        await ExecuteAsync(old, "CREATE FUNCTION purge() RETURNS int LANGUAGE sql AS 'DELETE FROM clients; SELECT 1'");
        await using var host = await HostAsync();

        var failure = await Assert.ThrowsAsync<LoadFailedException>(() => RunAsync(host, mapping: WithQuery("SELECT id, code, first, last, purge() AS x FROM clients"), source: new PostgreSqlLoadSource(old)));

        Assert.Contains("25006", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    // Two statements, a text that does not begin like a query.
    [InlineData("SELECT * FROM clients; DELETE FROM clients")]
    [InlineData("DELETE FROM clients")]
    public void A_mapping_whose_query_is_not_one_read_is_refused(string query)
        => Assert.Throws<LoadRefusedException>(() => LoadMapping.Parse(WithQuery(query)));

    [Theory]
    [InlineData("\"code\": { \"column\": \"code\" }", "\"code\": { \"column\": \"password_hash\" }")]
    [InlineData("\"number\": { \"column\": \"no\" }", "\"number\": { \"column\": \"api_key\" }")]
    [InlineData("\"from\": \"clients\",", "\"from\": \"clients\", \"query\": \"SELECT * FROM clients\",")]
    public async Task A_secret_column_is_never_read(string part, string replacement)
    {
        var old = await OldDatabaseAsync();
        await using var host = await HostAsync();

        var refused = await Assert.ThrowsAsync<LoadRefusedException>(() => RunAsync(host, mapping: OldMapping.Replace(part, replacement, StringComparison.Ordinal), source: new PostgreSqlLoadSource(old)));

        Assert.DoesNotContain("SECRET-HASH", refused.Message, StringComparison.Ordinal);
        Assert.Empty(await StateAsync(host));
    }

    [Fact]
    public async Task Neither_the_connection_string_nor_a_message_of_the_database_is_in_a_failure()
    {
        var connection = new NpgsqlConnectionStringBuilder(NewDatabase()) { Password = "wrong-SECRET-password", Pooling = false }.ConnectionString;
        await using var host = await HostAsync();

        var failure = await Assert.ThrowsAsync<LoadFailedException>(() => RunAsync(host, mapping: OldMapping, source: new PostgreSqlLoadSource(connection)));

        Assert.Null(failure.InnerException);
        Assert.DoesNotContain("SECRET", failure.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("postgres@", failure.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Host=", failure.ToString(), StringComparison.Ordinal);
    }
}

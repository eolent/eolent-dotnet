using System.Collections.Generic;
using Eolent.Kernel.Data.Contract;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Eolent.Kernel.Data.PostgreSql.Tests;

/// <summary>The imported tables contract on a real PostgreSQL: the version is <c>xmin</c>.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlImportedTableTests(PostgreSqlFixture fixture) : ImportedTableContract
{
    protected override string EmptyDatabase(string name) => fixture.EmptyConnectionString(name);

    protected override void UseProvider(DbContextOptionsBuilder builder, string connectionString) => builder.UseEolentPostgreSql(connectionString);

    protected override void MapVersion<T>(EntityTypeBuilder<T> builder) => builder.Property<uint>("xmin").HasColumnType("xid").IsRowVersion();

    protected override string VersionProperty => "xmin";

    protected override IReadOnlyList<string> Schema =>
    [
        "CREATE TABLE products (product_id serial PRIMARY KEY, name text NOT NULL, eolent_id uuid DEFAULT gen_random_uuid())",
        "CREATE UNIQUE INDEX products_eolent_id ON products (eolent_id)",
        "CREATE TABLE product_stock (product_id int PRIMARY KEY, count int NOT NULL)",
    ];

    protected override IReadOnlyList<string> Rules =>
    [
        "ALTER TABLE product_stock ADD CONSTRAINT product_stock_count CHECK (count >= 0)",
        "CREATE FUNCTION refuse_name() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.name LIKE 'refused%' THEN RAISE EXCEPTION 'no % here', NEW.name; END IF; RETURN NEW; END $$",
        "CREATE TRIGGER products_refuse BEFORE INSERT ON products FOR EACH ROW EXECUTE FUNCTION refuse_name()",
    ];

    protected override IReadOnlyList<string> RulesAtCommit =>
    [
        "CREATE FUNCTION refuse_count() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.count = 13 THEN RAISE EXCEPTION 'not 13'; END IF; RETURN NEW; END $$",
        "CREATE CONSTRAINT TRIGGER stock_later AFTER INSERT ON product_stock DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION refuse_count()",
        "CREATE FUNCTION keep_stock() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF OLD.count = 7 THEN RAISE EXCEPTION 'kept'; END IF; RETURN NULL; END $$",
        "CREATE CONSTRAINT TRIGGER stock_kept AFTER DELETE ON product_stock DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION keep_stock()",
    ];

    protected override IReadOnlyList<string> BreakIndex =>
    [
        "INSERT INTO products (name) VALUES ('same'), ('same')",
        "CREATE UNIQUE INDEX CONCURRENTLY products_name ON products (name)",
    ];

    protected override string ImpatientStockUpdate => "SET lock_timeout = '500ms'; UPDATE product_stock SET count = count + 1";
}

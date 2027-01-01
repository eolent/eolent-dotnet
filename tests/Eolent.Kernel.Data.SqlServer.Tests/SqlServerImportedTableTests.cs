using System.Collections.Generic;
using Eolent.Kernel.Data.Contract;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Eolent.Kernel.Data.SqlServer.Tests;

/// <summary>The imported tables contract on a real SQL Server: the version is a <c>rowversion</c> column.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerImportedTableTests(SqlServerFixture fixture) : ImportedTableContract
{
    protected override string EmptyDatabase(string name) => fixture.EmptyConnectionString(name);

    protected override void UseProvider(DbContextOptionsBuilder builder, string connectionString) => builder.UseEolentSqlServer(connectionString);

    protected override void MapVersion<T>(EntityTypeBuilder<T> builder) => builder.Property<byte[]>("eolent_version").IsRowVersion();

    protected override string VersionProperty => "eolent_version";

    protected override IReadOnlyList<string> Schema =>
    [
        "CREATE TABLE products (product_id int IDENTITY PRIMARY KEY, name nvarchar(100) NOT NULL, eolent_id uniqueidentifier NULL DEFAULT newid(), eolent_version rowversion)",
        "CREATE UNIQUE INDEX products_eolent_id ON products (eolent_id)",
        "CREATE TABLE product_stock (product_id int PRIMARY KEY, [count] int NOT NULL, eolent_version rowversion)",
    ];

    protected override IReadOnlyList<string> Rules =>
    [
        "ALTER TABLE product_stock ADD CONSTRAINT product_stock_count CHECK ([count] >= 0)",
        "CREATE TRIGGER products_refuse ON products AFTER INSERT AS IF EXISTS (SELECT 1 FROM inserted WHERE name LIKE 'refused%') BEGIN DECLARE @name nvarchar(100) = (SELECT TOP 1 name FROM inserted); RAISERROR(@name, 16, 1); ROLLBACK TRANSACTION END",
    ];

    protected override IReadOnlyList<string> BreakIndex => ["ALTER INDEX products_eolent_id ON products DISABLE"];

    protected override string ImpatientStockUpdate => "SET LOCK_TIMEOUT 500; UPDATE product_stock SET [count] = [count] + 1";
}

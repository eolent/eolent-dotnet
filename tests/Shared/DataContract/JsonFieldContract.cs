using System;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Eolent.Kernel.Data.Contract;

/// <summary>
/// The JSON field contract of the data layer (spec/api-conventions.md section 4): the value comes back equal as JSON, a save that changes nothing changes nothing although the database keeps the members
/// in its own order, and the column takes only JSON. One derived class per provider runs it.
/// </summary>
public abstract class JsonFieldContract
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    private const string Sample = """{"text":"line ž \n \" \\ 😀","none":null,"yes":true,"whole":9007199254740991,"part":1.5,"small":1E-07,"large":1E+300,"list":[1,"two",{"three":3}],"nested":{"empty":{},"a b":"c"},"zz":1,"a":2}""";

    /// <summary>Configures the provider for the database called <paramref name="database"/>.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private BillingContext Context(string database)
    {
        var builder = new DbContextOptionsBuilder<BillingContext>();
        UseProvider(builder, database);
        return new BillingContext(builder.Options, new AmbientTenantContext());
    }

    [Fact]
    public async Task A_value_comes_back_equal_and_saving_it_again_is_no_change()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(Tenant);
        Guid id;
        await using (var setup = Context(database))
        {
            await setup.Database.EnsureCreatedAsync();
            var profile = new Profile { Data = JsonField.Parse(Sample) };
            setup.Profiles.Add(profile);
            await setup.SaveChangesAsync();
            id = profile.Id;
        }

        await using var db = Context(database);
        var read = await db.Profiles.SingleAsync(p => p.Id == id);
        using var expected = JsonDocument.Parse(Sample);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, read.Data.Value), read.Data.Text);
        Assert.Null(read.Extra);

        var version = read.Version;
        read.Data = JsonField.Parse(Sample);
        await db.SaveChangesAsync();
        Assert.Equal(version, read.Version);

        read.Data = JsonField.Parse("""{"a":1}""");
        read.Extra = JsonField.Parse("""{"b":null}""");
        await db.SaveChangesAsync();
        Assert.NotEqual(version, read.Version);

        await using var fresh = Context(database);
        var changed = await fresh.Profiles.SingleAsync(p => p.Id == id);
        Assert.Equal("""{"a":1}""", changed.Data.Text);
        Assert.Equal("""{"b":null}""", changed.Extra!.Text);

        changed.Extra = null;
        await fresh.SaveChangesAsync();
        await using var last = Context(database);
        Assert.Null((await last.Profiles.SingleAsync(p => p.Id == id)).Extra);
    }

    [Fact]
    public async Task The_column_refuses_what_is_not_JSON()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(Tenant);
        await using var db = Context(database);
        await db.Database.EnsureCreatedAsync();
        db.Profiles.Add(new Profile());
        await db.SaveChangesAsync();
        var profiles = db.Model.FindEntityType(typeof(Profile))!;
        var table = db.GetService<Microsoft.EntityFrameworkCore.Storage.ISqlGenerationHelper>();
        var sql = $"UPDATE {table.DelimitIdentifier(profiles.GetTableName()!)} SET {table.DelimitIdentifier("Data")} = 'not json'";
        await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => db.Database.ExecuteSqlRawAsync(sql));
    }
}

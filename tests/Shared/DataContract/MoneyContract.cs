using System;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Billing.Domain;
using Eolent.Kernel.Monetary;
using KernelCurrency = Eolent.Kernel.Monetary.Currency;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data.Contract;

/// <summary>Money in the database (<see cref="MoneyMapping"/>): the amount and the currency come back exactly, a currency keeps its own decimals, and the largest and the smallest amounts fit.</summary>
public abstract class MoneyContract
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    /// <summary>Configures the provider for the database called <paramref name="database"/>.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private BillingContext Context(string database)
    {
        var builder = new DbContextOptionsBuilder<BillingContext>();
        UseProvider(builder, database);
        return new BillingContext(builder.Options, new AmbientTenantContext());
    }

    [Fact]
    public async Task Amounts_and_currencies_come_back_exactly()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(Tenant);
        await using (var db = Context(database))
        {
            db.Charges.AddRange(
                new Charge { Price = new Money(1234.5m, KernelCurrency.Of("CZK")), Tax = new Money(259.25m, KernelCurrency.Of("CZK")) },
                new Charge { Price = new Money(100m, KernelCurrency.Of("JPY")), Tax = new Money(10m, KernelCurrency.Of("JPY")) },
                new Charge { Price = new Money(999999999999999.9999m, KernelCurrency.Of("KWD")), Tax = new Money(-0.0001m, KernelCurrency.Of("CLF")) },
                new Charge { Price = new Money(0m, KernelCurrency.Of("EUR")), Tax = new Money(0.07m, KernelCurrency.Of("EUR")) });
            await db.SaveChangesAsync();
        }

        await using var read = Context(database);
        var charges = (await read.Charges.AsNoTracking().ToListAsync()).OrderBy(static c => c.Price.Currency.Code, StringComparer.Ordinal).ThenBy(static c => c.Price.Amount).ToList();

        Assert.Equal(
            ["CZK 1234.5000", "EUR 0.0000", "JPY 100.0000", "KWD 999999999999999.9999"],
            charges.Select(static c => c.Price.Currency.Code + " " + c.Price.Amount.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal(new Money(259.25m, KernelCurrency.Of("CZK")), charges[0].Tax);
        Assert.Equal(new Money(-0.0001m, KernelCurrency.Of("CLF")), charges[3].Tax);
        // A currency read back has its own decimals (the value is rebuilt from the code).
        Assert.Equal(0, charges[2].Price.Currency.Decimals);
        Assert.Equal(3, charges[3].Price.Currency.Decimals);
    }

    [Fact]
    public async Task An_amount_with_more_decimals_than_the_column_is_refused_before_the_database_rounds_it_silently()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(Tenant);
        await using var db = Context(database);
        db.Charges.Add(new Charge { Price = new Money(1.23456m, KernelCurrency.Of("CZK")), Tax = new Money(0m, KernelCurrency.Of("CZK")) });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());

        Assert.Contains("more than 4 decimals", error.Message, StringComparison.Ordinal);
        await using var check = Context(database);
        Assert.Equal(0, await check.Charges.CountAsync());
    }

    [Fact]
    public async Task An_amount_that_is_too_large_for_the_column_is_refused_with_a_clear_message()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(Tenant);
        await using var db = Context(database);
        db.Charges.Add(new Charge { Price = new Money(1_000_000_000_000_000m, KernelCurrency.Of("CZK")), Tax = new Money(0m, KernelCurrency.Of("CZK")) });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());

        Assert.Contains("too large", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_amount_with_trailing_zeros_beyond_the_scale_is_the_same_value_and_is_accepted()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(Tenant);
        await using var db = Context(database);
        db.Charges.Add(new Charge { Price = new Money(1.230000m, KernelCurrency.Of("CZK")), Tax = new Money(0m, KernelCurrency.Of("CZK")) });
        await db.SaveChangesAsync();
        await using var read = Context(database);
        Assert.Equal(1.23m, (await read.Charges.AsNoTracking().SingleAsync()).Price.Amount);
    }

    [Fact]
    public async Task A_currency_with_custom_decimals_cannot_be_stored()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(Tenant);
        await using var db = Context(database);
        db.Charges.Add(new Charge { Price = new Money(1m, KernelCurrency.Of("XAU", 0)), Tax = new Money(0m, KernelCurrency.Of("CZK")) });

        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    /// <summary>Run by the real databases: the in-memory provider cannot translate a member of a complex property.</summary>
    protected async Task FiltersAndSortingOnTheAmountRunInTheDatabaseAsync()
    {
        var database = Guid.NewGuid().ToString();
        using var _ = AmbientTenantContext.Use(Tenant);
        await using (var db = Context(database))
        {
            db.Charges.AddRange(Enumerable.Range(1, 5).Select(i => new Charge { Price = new Money(i * 10m, KernelCurrency.Of("CZK")), Tax = new Money(i, KernelCurrency.Of("CZK")) }));
            await db.SaveChangesAsync();
        }

        await using var read = Context(database);
        Assert.Equal([30m, 40m, 50m], await read.Charges.Where(c => c.Price.Amount >= 30m).OrderBy(c => c.Price.Amount).Select(c => c.Price.Amount).ToListAsync());
        Assert.Equal(150m, await read.Charges.SumAsync(c => c.Price.Amount));
    }
}

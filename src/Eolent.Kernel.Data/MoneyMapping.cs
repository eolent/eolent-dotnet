using System;
using System.Linq.Expressions;
using Eolent.Kernel.Monetary;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Eolent.Kernel.Data;

/// <summary>Maps <see cref="Money"/> to two columns: the amount as <c>numeric(19,4)</c> and the currency as <c>char(3)</c>.</summary>
public static class MoneyMapping
{
    /// <summary>The precision of a stored amount: 15 digits before the decimal point and 4 after, so every ISO currency fits. The database rounds an amount with more decimals silently instead of refusing it, so the data layer refuses it first (a save that has a money value with more than <see cref="Scale"/> decimals throws): round amounts to the currency's decimals in the domain before saving.</summary>
    public const int Precision = 19;

    /// <summary>The scale of a stored amount.</summary>
    public const int Scale = 4;

    /// <summary>The bound of a stored amount: its absolute value is below 10^15 (the 15 digits before the decimal point that <c>numeric(19,4)</c> holds).</summary>
    public const decimal MaxAbsoluteAmount = 1_000_000_000_000_000m;

    private static readonly ValueConverter<Currency, string> CurrencyConverter = new(static c => c.CodeForTransport(), static s => Currency.Of(s));

    /// <summary>
    /// Stores the money property in the columns <c>&lt;prefix&gt;Amount</c> and <c>&lt;prefix&gt;Currency</c> of the entity's table (the prefix defaults to the property name). The property is required.
    /// </summary>
    public static EntityTypeBuilder<TEntity> OwnsMoney<TEntity>(this EntityTypeBuilder<TEntity> entity, Expression<Func<TEntity, Money>> property, string? prefix = null)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(property);
        var name = prefix ?? (property.Body as MemberExpression)?.Member.Name
            ?? throw new ArgumentException("The property must be a member of the entity (e => e.Price), or give the prefix of the columns.", nameof(property));
        entity.ComplexProperty(property, money =>
        {
            money.IsRequired();
            money.Property(static m => m.Amount).HasColumnName(name + "Amount").HasPrecision(Precision, Scale);
            money.Property(static m => m.Currency).HasColumnName(name + "Currency").HasMaxLength(3).IsFixedLength().HasConversion(CurrencyConverter);
        });
        return entity;
    }
}

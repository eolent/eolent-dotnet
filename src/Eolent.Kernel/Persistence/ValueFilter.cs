using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;

namespace Eolent.Kernel.Persistence;

/// <summary>What a list filters a number, a date, an instant or a yes-or-no property by: values one of which it has, and the bounds of a range.</summary>
/// <typeparam name="T">The type of the property.</typeparam>
/// <param name="AnyOf">The values one of which the property has, or null.</param>
/// <param name="Gte">The property is this or more, or null.</param>
/// <param name="Gt">The property is more than this, or null.</param>
/// <param name="Lte">The property is this or less, or null.</param>
/// <param name="Lt">The property is less than this, or null.</param>
public sealed record ValueFilter<T>(IReadOnlyCollection<T>? AnyOf = null, T? Gte = null, T? Gt = null, T? Lte = null, T? Lt = null)
    where T : struct;

/// <summary>Applies a <see cref="ValueFilter{T}"/> to a query.</summary>
public static class ValueFilterExtensions
{
    /// <summary>The items whose property passes the filter; all of them when there is no filter. An item without a value passes no filter.</summary>
    /// <typeparam name="TItem">The type of an item.</typeparam>
    /// <typeparam name="T">The type of the property.</typeparam>
    /// <param name="items">The items.</param>
    /// <param name="property">The property.</param>
    /// <param name="filter">The filter, or null.</param>
    /// <returns>The query with the conditions.</returns>
    public static IQueryable<TItem> WhereValue<TItem, T>(this IQueryable<TItem> items, Expression<Func<TItem, T?>> property, ValueFilter<T>? filter)
        where T : struct
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(property);
        if (filter is null)
        {
            return items;
        }

        var body = property.Body;
        if (filter.AnyOf is { } values)
        {
            var wanted = Expression.Constant(values.Select(static v => (T?)v).ToList());
            items = items.Where(Expression.Lambda<Func<TItem, bool>>(Expression.Call(wanted, nameof(List<T?>.Contains), null, body), property.Parameters));
        }

        foreach (var (bound, compare) in new (T? Bound, Func<Expression, Expression, BinaryExpression> Compare)[]
        {
            (filter.Gte, Expression.GreaterThanOrEqual),
            (filter.Gt, Expression.GreaterThan),
            (filter.Lte, Expression.LessThanOrEqual),
            (filter.Lt, Expression.LessThan),
        })
        {
            if (bound is { } value)
            {
                var captured = Expression.Property(Expression.Constant(new Box<T?>(value)), nameof(Box<T?>.Value));
                items = items.Where(Expression.Lambda<Func<TItem, bool>>(compare(body, captured), property.Parameters));
            }
        }

        return items;
    }

    private sealed record Box<TValue>(TValue Value);
}

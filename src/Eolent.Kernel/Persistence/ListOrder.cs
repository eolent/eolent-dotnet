using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;

namespace Eolent.Kernel.Persistence;

/// <summary>
/// The properties a list can be sorted by, and keyset paging in any of them: stable under inserts, with no offset to skip. The id breaks ties between items that have the same value, in the same direction.
/// A property that can be sorted by must always have a value.
/// </summary>
/// <typeparam name="T">The type of an item.</typeparam>
public sealed class ListOrder<T>
    where T : class
{
    private readonly Expression<Func<T, Guid>> _id;
    private readonly Func<T, Guid> _idOf;
    private readonly Dictionary<string, Property> _properties = new(StringComparer.Ordinal);

    /// <summary>Creates an order with no property yet.</summary>
    /// <param name="id">The identifier of an item.</param>
    public ListOrder(Expression<Func<T, Guid>> id)
    {
        ArgumentNullException.ThrowIfNull(id);
        _id = id;
        _idOf = id.Compile();
    }

    /// <summary>Adds a property to sort by.</summary>
    /// <typeparam name="TKey">Its type: text, a number, a date or an instant.</typeparam>
    /// <param name="name">Its name in the <c>sort</c> parameter.</param>
    /// <param name="key">The property.</param>
    /// <returns>This order.</returns>
    public ListOrder<T> By<TKey>(string name, Expression<Func<T, TKey>> key)
        where TKey : IParsable<TKey>
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(key);
        _properties.Add(name, new Property<TKey>(key));
        return this;
    }

    /// <summary>The items in the order of a property and, with <paramref name="afterKey"/>, only those after that position.</summary>
    /// <param name="items">The items.</param>
    /// <param name="name">The property.</param>
    /// <param name="ascending">The direction.</param>
    /// <param name="afterKey">The value of the property of the last item of the page before, as <see cref="KeyOf"/> wrote it; null for the first page.</param>
    /// <param name="afterId">The identifier of that item.</param>
    /// <returns>The query, ordered.</returns>
    public IQueryable<T> Apply(IQueryable<T> items, string name, bool ascending, string? afterKey = null, Guid afterId = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        return Of(name).Apply(items, _id, ascending, afterKey, afterId);
    }

    /// <summary>The value of the property of an item as text: with its identifier, the position after it.</summary>
    /// <param name="item">The item.</param>
    /// <param name="name">The property.</param>
    /// <returns>The value.</returns>
    public string KeyOf(T item, string name)
    {
        ArgumentNullException.ThrowIfNull(item);
        return Of(name).Text(item);
    }

    /// <summary>The identifier of an item.</summary>
    /// <param name="item">The item.</param>
    /// <returns>The identifier.</returns>
    public Guid IdOf(T item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return _idOf(item);
    }

    private Property Of(string name) => _properties.TryGetValue(name, out var property) ? property : throw new ArgumentException($"The list cannot be sorted by \"{name}\".", nameof(name));

    private abstract class Property
    {
        public abstract IQueryable<T> Apply(IQueryable<T> items, Expression<Func<T, Guid>> id, bool ascending, string? afterKey, Guid afterId);

        public abstract string Text(T item);
    }

    private sealed class Property<TKey>(Expression<Func<T, TKey>> key) : Property
        where TKey : IParsable<TKey>
    {
        private readonly Func<T, TKey> _read = key.Compile();

        public override IQueryable<T> Apply(IQueryable<T> items, Expression<Func<T, Guid>> id, bool ascending, string? afterKey, Guid afterId)
        {
            if (afterKey is not null)
            {
                var item = key.Parameters[0];
                var last = Captured(TKey.Parse(afterKey, CultureInfo.InvariantCulture));
                var lastId = Captured(afterId);
                var idOfItem = new Swap(id.Parameters[0], item).Visit(id.Body);
                var compareIds = Expression.Call(idOfItem, nameof(Guid.CompareTo), null, lastId);
                Expression beyond = typeof(TKey) == typeof(string)
                    ? Compared(Expression.Call(typeof(string), nameof(string.Compare), null, key.Body, last), ascending)
                    : ascending ? Expression.GreaterThan(key.Body, last) : Expression.LessThan(key.Body, last);
                var after = Expression.OrElse(beyond, Expression.AndAlso(Expression.Equal(key.Body, last), Compared(compareIds, ascending)));
                items = items.Where(Expression.Lambda<Func<T, bool>>(after, item));
            }

            return ascending ? items.OrderBy(key).ThenBy(id) : items.OrderByDescending(key).ThenByDescending(id);
        }

        public override string Text(T item)
        {
            var value = _read(item);
            return value switch
            {
                DateTimeOffset at => at.ToString("O", CultureInfo.InvariantCulture),
                DateTime local => local.ToString("O", CultureInfo.InvariantCulture),
                DateOnly day => day.ToString("O", CultureInfo.InvariantCulture),
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString() ?? string.Empty,
            };
        }

        private static BinaryExpression Compared(Expression comparison, bool ascending)
            => ascending ? Expression.GreaterThan(comparison, Expression.Constant(0)) : Expression.LessThan(comparison, Expression.Constant(0));

        // A member of a captured object, so that the database provider sends the value as a parameter.
        private static MemberExpression Captured<TValue>(TValue value) => Expression.Property(Expression.Constant(new Box<TValue>(value)), nameof(Box<TValue>.Value));
    }

    private sealed record Box<TValue>(TValue Value);

    private sealed class Swap(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}

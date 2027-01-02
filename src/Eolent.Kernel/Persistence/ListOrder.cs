using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;

namespace Eolent.Kernel.Persistence;

/// <summary>
/// The properties a list can be sorted by, and keyset paging in any of them: stable under inserts, with no offset to skip. The id breaks ties between items that have the same value, in the same direction.
/// A property added with <see cref="By{TKey}"/> must always have a value; one that may be empty is added with <c>ByOptional</c>, and the items without a value come last in both directions.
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
        _properties.Add(name, new Property<TKey>(key, static text => TKey.Parse(text, CultureInfo.InvariantCulture), optional: false));
        return this;
    }

    /// <summary>Adds a text to sort by that an item may be without. Items without it come last, ascending and descending.</summary>
    /// <param name="name">Its name in the <c>sort</c> parameter.</param>
    /// <param name="key">The property; null where the item has no value (also when the row that would hold it is not there).</param>
    /// <returns>This order.</returns>
    public ListOrder<T> ByOptional(string name, Expression<Func<T, string?>> key)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(key);
        _properties.Add(name, new Property<string?>(key, static text => text, optional: true));
        return this;
    }

    /// <summary>Adds a number, a date or an instant to sort by that an item may be without. Items without it come last, ascending and descending.</summary>
    /// <typeparam name="TKey">Its type.</typeparam>
    /// <param name="name">Its name in the <c>sort</c> parameter.</param>
    /// <param name="key">The property; null where the item has no value (also when the row that would hold it is not there).</param>
    /// <returns>This order.</returns>
    public ListOrder<T> ByOptional<TKey>(string name, Expression<Func<T, TKey?>> key)
        where TKey : struct, IParsable<TKey>
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(key);
        _properties.Add(name, new Property<TKey?>(key, static text => TKey.Parse(text, CultureInfo.InvariantCulture), optional: true));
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

    /// <summary>
    /// The value of the property of an item as text: with its identifier, the position after it. For a property added with <c>ByOptional</c> the text is empty where the item has no value, and starts with <c>=</c> where it has one,
    /// so that an empty text and no value stay apart.
    /// </summary>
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

    private sealed class Property<TKey>(Expression<Func<T, TKey>> key, Func<string, TKey> parse, bool optional) : Property
    {
        private const char Present = '=';

        private readonly Func<T, TKey> _read = key.Compile();

        public override IQueryable<T> Apply(IQueryable<T> items, Expression<Func<T, Guid>> id, bool ascending, string? afterKey, Guid afterId)
        {
            var item = key.Parameters[0];
            var none = optional ? Expression.Equal(key.Body, Expression.Constant(null, typeof(TKey))) : null;
            if (afterKey is not null)
            {
                var lastId = Captured(afterId);
                var idOfItem = new Swap(id.Parameters[0], item).Visit(id.Body);
                var beyondId = Compared(Expression.Call(idOfItem, nameof(Guid.CompareTo), null, lastId), ascending);
                Expression after;
                if (optional && afterKey.Length == 0)
                {
                    // The last item of the page before has no value: only items without one follow it.
                    after = Expression.AndAlso(none!, beyondId);
                }
                else
                {
                    var last = Captured(parse(optional ? Value(afterKey) : afterKey));
                    Expression beyond = typeof(TKey) == typeof(string)
                        ? Compared(Expression.Call(typeof(string), nameof(string.Compare), null, key.Body, last), ascending)
                        : ascending ? Expression.GreaterThan(key.Body, last) : Expression.LessThan(key.Body, last);
                    after = Expression.OrElse(beyond, Expression.AndAlso(Expression.Equal(key.Body, last), beyondId));

                    // The items without a value come after every value, whichever the direction.
                    after = optional ? Expression.OrElse(after, none!) : after;
                }

                items = items.Where(Expression.Lambda<Func<T, bool>>(after, item));
            }

            if (!optional)
            {
                return ascending ? items.OrderBy(key).ThenBy(id) : items.OrderByDescending(key).ThenByDescending(id);
            }

            // A database puts the empty values first or last by itself, and not all alike: whether there is a value is ordered first, and false comes before true.
            var empty = items.OrderBy(Expression.Lambda<Func<T, bool>>(none!, item));
            return ascending ? empty.ThenBy(key).ThenBy(id) : empty.ThenByDescending(key).ThenByDescending(id);
        }

        public override string Text(T item)
        {
            var value = _read(item);
            var text = value switch
            {
                null => null,
                DateTimeOffset at => at.ToString("O", CultureInfo.InvariantCulture),
                DateTime local => local.ToString("O", CultureInfo.InvariantCulture),
                DateOnly day => day.ToString("O", CultureInfo.InvariantCulture),
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString(),
            };
            return !optional ? text ?? string.Empty : text is null ? string.Empty : Present + text;
        }

        private static string Value(string afterKey)
            => afterKey[0] == Present ? afterKey[1..] : throw new FormatException("The position of an optional property is not one that KeyOf wrote.");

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

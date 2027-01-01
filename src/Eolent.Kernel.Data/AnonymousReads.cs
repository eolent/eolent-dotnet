using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data;

/// <summary>What the data layer answers for a request that has no caller.</summary>
internal static class EolentDbContextAnonymousReads
{
    private static readonly MethodInfo Query = typeof(EolentDbContextAnonymousReads).GetMethod(nameof(QueryAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>
    /// Whether the current tenant has a row of <paramref name="entityType"/> with this id that is not soft-deleted, <b>whoever may see it</b>: the rule about which records a person sees is not applied. For an answer
    /// that needs no caller, such as a published picture; never use it to decide what a person sees.
    /// </summary>
    public static Task<bool> HasLiveRowAsync(this EolentDbContext context, Type entityType, Guid id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entityType);
        return (Task<bool>)Query.MakeGenericMethod(entityType).Invoke(null, [context, id, cancellationToken])!;
    }

    private static Task<bool> QueryAsync<T>(EolentDbContext context, Guid id, CancellationToken cancellationToken)
        where T : class
    {
        var key = context.Model.FindEntityType(typeof(T))?.FindPrimaryKey()?.Properties is [var property] && property.ClrType == typeof(Guid)
            ? property.Name
            : throw new InvalidOperationException($"{typeof(T).Name} has no single Guid key.");

        // The tenant and soft delete filters stay.
        return context.Set<T>().IgnoreQueryFilters([RecordAccessModelConvention.FilterName]).AnyAsync(e => EF.Property<Guid>(e, key) == id, cancellationToken);
    }
}

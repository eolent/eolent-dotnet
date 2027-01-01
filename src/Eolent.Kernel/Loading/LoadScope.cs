using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;

namespace Eolent.Kernel.Loading;

/// <summary>
/// The silence of a load of old data (spec/load.md section 6). While a scope is open in the current flow of execution, a unit of work publishes no event, no mail and no job run is queued, and a create takes its
/// identifiers from the load. Only the load library (<c>Eolent.Kernel.Load</c>) opens one: there is no public way in, and it refuses to open while a caller is set, which is what a request has.
/// </summary>
public sealed class LoadScope
{
    private static readonly AsyncLocal<LoadScope?> Value = new();

    private Func<int, Guid>? _further;
    private int _used;

    private LoadScope()
    {
    }

    /// <summary>Whether the current flow of execution runs inside a load. A module that sends or queues something outside its unit of work asks this and does nothing when it is true.</summary>
    public static bool IsActive => Value.Value is not null;

    internal static LoadScope? Current => Value.Value;

    // The record of the item being created; null between items.
    internal Guid? RecordId { get; private set; }

    // Whether the record of the item is of an owned entity and has neither an owner nor a department.
    internal bool Unowned { get; set; }

    // Whether the writes of the item get their ordinary audit entry: an overwrite of a change that a person made, and a delete of a record whose old row is gone (spec/load.md section 7.1).
    internal bool Audited { get; set; }

    // The version the record of the item had before the first save that changed it.
    internal string? RecordBefore { get; set; }

    // The version the record had after the last save that wrote it, for the load map.
    internal string? RecordVersion { get; set; }

    // The records that existed already and that this item changed, such as one a handler keeps right: the version before and after. The load map follows these writes (spec/load.md section 9.1).
    internal Dictionary<Guid, (string From, string To)> Changed { get; } = [];

    internal void Change(Guid id, string from, string to) => Changed[id] = (Changed.TryGetValue(id, out var earlier) ? earlier.From : from, to);

    internal static IDisposable Enter()
    {
        if (Value.Value is not null)
        {
            throw new InvalidOperationException("A load scope is already open.");
        }

        if (new AmbientCaller().Current is not null)
        {
            throw new InvalidOperationException("A load does not run for a caller: it is not part of a request (spec/load.md section 2).");
        }

        Value.Value = new LoadScope();
        return new Exit();
    }

    // The next identifiers of this item: the record's own first, then further ones that are derived from it too. The callback counts them from 1, because 0 is the record itself (LoadKey.IdOf).
    // A record that exists already keeps its id, so every identifier asked for is a further one.
    internal IDisposable Item(Guid recordId, Func<int, Guid> further, bool exists = false)
    {
        RecordId = recordId;
        RecordBefore = null;
        Audited = false;
        RecordVersion = null;
        Unowned = false;
        Changed.Clear();
        _further = further;
        _used = exists ? 1 : 0;
        return new EndOfItem(this);
    }

    internal Guid? NextId() => RecordId is not { } id ? null : _used++ == 0 ? id : _further!(_used - 1);

    private sealed class Exit : IDisposable
    {
        public void Dispose() => Value.Value = null;
    }

    private sealed class EndOfItem(LoadScope scope) : IDisposable
    {
        public void Dispose()
        {
            scope.RecordId = null;
            scope.Audited = false;
            scope._further = null;
        }
    }
}

/// <summary>What a module calls when it erases a record that a load may have written (spec/load.md section 9.3).</summary>
public interface ILoadErasure
{
    /// <summary>
    /// Records that the old records the record of <paramref name="entity"/> (<c>Module.Entity</c>) was loaded from are never loaded again, and removes their map rows and the record's marks. Call it in the unit of work that
    /// erases the record: nothing is saved until that unit of work is committed.
    /// </summary>
    Task ForgetAsync(string entity, Guid recordId, CancellationToken cancellationToken);
}

/// <summary>A row that sends something or runs something later, such as an outbox message, a queued e-mail or a job run. The data layer does not save one that is added inside a <see cref="LoadScope"/>.</summary>
public interface IOutboundRow
{
}

/// <summary>Marks an application as a load program. A web host that finds it does not start: no HTTP route may reach a load (spec/load.md section 2).</summary>
public sealed class LoadProgramMarker
{
}

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Kernel.Audit;

/// <summary>The position after which the next page of a history starts: the last entry of the previous page.</summary>
public sealed record HistoryPosition(DateTimeOffset OccurredAt, Guid Id);

/// <summary>An entry of the log about one record: where it stands, and the whole entry as JSON in the form of spec/audit.md section 2.</summary>
public sealed record HistoryEntry(DateTimeOffset OccurredAt, Guid Id, string Json);

/// <summary>A page of the history of one record, newest first.</summary>
public sealed record HistoryEntries(IReadOnlyList<HistoryEntry> Items, bool HasMore);

/// <summary>
/// Reads the entries of one record from the audit log of the current tenant (spec/history.md). The audit module offers it, so that a module never reads the audit tables. It applies no permission and no record access:
/// the caller has read the record by its own rules first.
/// </summary>
public interface IRecordHistoryReader
{
    /// <summary>
    /// The entries with outcome <c>succeeded</c> and kind create, update, delete, restore or action whose resource is the record, or whose parent is it (its lines), newest first.
    /// </summary>
    Task<HistoryEntries> ReadAsync(string resourceType, string resourceId, int limit, HistoryPosition? after, CancellationToken cancellationToken);
}

/// <summary>The display names of people of the current tenant, for a history. The identity module offers it; without it a history has ids only.</summary>
public interface IPersonNames
{
    /// <summary>The display name of each of these ids that is a person with a name; other ids are left out.</summary>
    Task<IReadOnlyDictionary<Guid, string>> GetAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);
}

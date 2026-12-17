using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Audit.Domain;

namespace Eolent.Audit.Application;

/// <summary>The filters of the list operation (spec/audit.md section 6): equality with "any of" lists, and range bounds on <c>occurredAt</c>.</summary>
public sealed class AuditFilter
{
    /// <summary><c>occurredAt</c> greater than or equal to.</summary>
    public DateTimeOffset? OccurredAtGte { get; init; }

    /// <summary><c>occurredAt</c> greater than.</summary>
    public DateTimeOffset? OccurredAtGt { get; init; }

    /// <summary><c>occurredAt</c> less than or equal to.</summary>
    public DateTimeOffset? OccurredAtLte { get; init; }

    /// <summary><c>occurredAt</c> less than.</summary>
    public DateTimeOffset? OccurredAtLt { get; init; }

    /// <summary><c>actor.id</c>.</summary>
    public IReadOnlyList<Guid> ActorIds { get; init; } = [];

    /// <summary><c>actor.type</c>.</summary>
    public IReadOnlyList<string> ActorTypes { get; init; } = [];

    /// <summary><c>onBehalfOf.id</c>.</summary>
    public IReadOnlyList<Guid> OnBehalfOfIds { get; init; } = [];

    /// <summary><c>kind</c>.</summary>
    public IReadOnlyList<string> Kinds { get; init; } = [];

    /// <summary><c>outcome</c>.</summary>
    public IReadOnlyList<string> Outcomes { get; init; } = [];

    /// <summary><c>operation</c>.</summary>
    public IReadOnlyList<string> Operations { get; init; } = [];

    /// <summary><c>resource.type</c>.</summary>
    public IReadOnlyList<string> ResourceTypes { get; init; } = [];

    /// <summary>Resource types whose entries the caller may not see: the entities with record access whose ReadAll the caller does not hold (spec/audit.md section 6).</summary>
    public IReadOnlyList<string> HiddenResourceTypes { get; init; } = [];

    /// <summary><c>resource.id</c>.</summary>
    public IReadOnlyList<string> ResourceIds { get; init; } = [];

    /// <summary><c>traceId</c>.</summary>
    public IReadOnlyList<string> TraceIds { get; init; } = [];
}

/// <summary>The position after which the next page starts: the last item of the previous page, in the order of the request.</summary>
public sealed record AuditPosition(DateTimeOffset OccurredAt, Guid Id);

/// <summary>A list request: at most <paramref name="Limit"/> entries, ordered by <c>occurredAt</c> and then id.</summary>
public sealed record AuditListQuery(int Limit, bool Descending, AuditFilter Filter, AuditPosition? After, bool IncludeTotal);

/// <summary>A page of the log.</summary>
/// <param name="Items">The entries of the page, at most the limit.</param>
/// <param name="HasMore">Whether more entries follow the last one.</param>
/// <param name="Total">How many entries match the filter, only when asked for.</param>
public sealed record AuditPage(IReadOnlyList<AuditEntry> Items, bool HasMore, int? Total);

/// <summary>Reads the current tenant's log. Entries of another tenant do not exist for it, and there is no write.</summary>
public interface IAuditLogReader
{
    /// <summary>The entry with this id in the current tenant's log, or null.</summary>
    Task<AuditEntry?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>A page of the current tenant's log.</summary>
    Task<AuditPage> ListAsync(AuditListQuery query, CancellationToken cancellationToken);
}

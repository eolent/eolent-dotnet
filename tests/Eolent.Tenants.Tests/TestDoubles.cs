using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Events;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Tenants.Application;
using Eolent.Tenants.Domain;

namespace Eolent.Tenants.Tests;

/// <summary>The doubles the use-case tests share: the store in lists, a unit of work that counts, an outbox that records, a clock the test sets.</summary>
internal class MemoryStore : ITenantStore
{
    public List<Tenant> Rows { get; } = [];

    public List<ReleasedSlug> Released { get; } = [];

    public List<PendingAdministrator> Pending { get; } = [];

    public Task<Tenant?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(r => r.Id == id));

    public Task<IReadOnlyList<Tenant>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<Tenant>>([.. Rows.Where(r => ids.Contains(r.Id))]);

    public Task<Tenant?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(r => r.Slug == slug));

    public Task<IReadOnlyList<Tenant>> SearchAsync(string text, int limit, TenantStatus? status, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<Tenant>>([.. Rows.Where(r => (r.Slug.Contains(text, StringComparison.Ordinal) || r.Name.Contains(text, StringComparison.Ordinal)) && (status is null || r.Status == status)).Take(limit)]);

    public Task<TenantPage> ListAsync(int limit, TenantPosition? after, TenantStatus? status, CancellationToken cancellationToken)
    {
        var rows = Rows.Where(r => status is null || r.Status == status).OrderByDescending(static r => r.CreatedAt).ToList();
        return Task.FromResult(new TenantPage([.. rows.Take(limit)], rows.Count > limit));
    }

    public virtual Task<int> CountAsync(TenantStatus? status, CancellationToken cancellationToken) => Task.FromResult(Rows.Count(r => status is null || r.Status == status));

    public void Add(Tenant tenant) => Rows.Add(tenant);

    public Task<ReleasedSlug?> GetReleasedAsync(string slug, CancellationToken cancellationToken) => Task.FromResult(Released.SingleOrDefault(r => r.Slug == slug));

    public void AddReleased(ReleasedSlug released) => Released.Add(released);

    public void RemoveReleased(ReleasedSlug released) => Released.Remove(released);

    public Task<PendingAdministrator?> GetPendingAdministratorAsync(Guid tenantId, CancellationToken cancellationToken) => Task.FromResult(Pending.SingleOrDefault(p => p.Id == tenantId));

    public void AddPendingAdministrator(PendingAdministrator pending) => Pending.Add(pending);

    public void RemovePendingAdministrator(PendingAdministrator pending) => Pending.Remove(pending);

    public Task<IReadOnlyList<PendingAdministrator>> GetExpiredPendingAdministratorsAsync(DateTimeOffset before, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<PendingAdministrator>>([.. Pending.Where(p => p.CreatedAt < before)]);
}

internal sealed class CountingUnit : IUnitOfWork
{
    public int Commits { get; private set; }

    public Exception? FailWith { get; set; }

    public Action? BeforeFail { get; set; }

    public Task CommitAsync(CancellationToken cancellationToken)
    {
        if (FailWith is { } failure)
        {
            BeforeFail?.Invoke();
            throw failure;
        }

        Commits++;
        return Task.CompletedTask;
    }

    public Task<T> ExecuteSerializableAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken) => work(cancellationToken);
}

internal sealed class RecordingOutbox : IOutbox
{
    public List<(string Type, object Data)> Published { get; } = [];

    public IReadOnlyList<EventEnvelope> Pending => [];

    public void Add(EventEnvelope envelope)
    {
    }

    public EventEnvelope Publish<TData>(string type, TData data, string? subject = null)
        where TData : notnull
    {
        Published.Add((type, data));
        return null!;
    }

    public void Clear() => Published.Clear();
}

internal sealed class Ids : IIdGenerator
{
    public Guid NewId() => Guid.CreateVersion7();
}

internal sealed class Clock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class Reserved(params string[] labels) : IReservedSlugs
{
    public bool IsReserved(string slug) => labels.Contains(slug);
}

internal sealed class Invalidations : ITenantCacheInvalidator
{
    public List<(Guid Id, string[] Slugs)> Calls { get; } = [];

    public void Invalidate(Guid tenantId, params string[] slugs) => Calls.Add((tenantId, slugs));
}

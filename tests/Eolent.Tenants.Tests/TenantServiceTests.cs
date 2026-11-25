using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Tenants.Application;
using Eolent.Tenants.Contracts;
using Eolent.Tenants.Domain;

namespace Eolent.Tenants.Tests;

/// <summary>The use cases, with the store replaced by lists in memory: the rules of the module are tested without a database.</summary>
public sealed class TenantServiceTests
{
    private sealed class MemoryStore : ITenantStore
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

        public Task<int> CountAsync(TenantStatus? status, CancellationToken cancellationToken) => Task.FromResult(Rows.Count(r => status is null || r.Status == status));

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

    private sealed class CountingUnit : IUnitOfWork
    {
        public int Commits { get; private set; }

        public Exception? FailWith { get; set; }

        public Task CommitAsync(CancellationToken cancellationToken)
        {
            if (FailWith is { } failure)
            {
                throw failure;
            }

            Commits++;
            return Task.CompletedTask;
        }

        public Task<T> ExecuteSerializableAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken) => work(cancellationToken);
    }

    private sealed class RecordingOutbox : IOutbox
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

    private sealed class Ids : IIdGenerator
    {
        public Guid NewId() => Guid.CreateVersion7();
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Reserved(params string[] labels) : IReservedSlugs
    {
        public bool IsReserved(string slug) => labels.Contains(slug);
    }

    private sealed class Invalidations : ITenantCacheInvalidator
    {
        public List<(Guid Id, string[] Slugs)> Calls { get; } = [];

        public void Invalidate(Guid tenantId, params string[] slugs) => Calls.Add((tenantId, slugs));
    }

    private sealed record Setup(TenantService Service, MemoryStore Store, CountingUnit Unit, RecordingOutbox Outbox, Clock Clock, Invalidations Cache);

    private static Setup Create(TenantsOptions? options = null)
    {
        var store = new MemoryStore();
        var unit = new CountingUnit();
        var outbox = new RecordingOutbox();
        var clock = new Clock();
        var cache = new Invalidations();
        var service = new TenantService(store, unit, new Ids(), clock, outbox, new Reserved("api", "www"), cache, options ?? new TenantsOptions());
        return new Setup(service, store, unit, outbox, clock, cache);
    }

    private static Task<Tenant> CreateAsync(Setup s, string slug, string name = "A tenant", string? administrator = null)
        => s.Service.CreateAsync(new CreateTenant(slug, name, administrator is null ? null : new AdministratorRequest(administrator)), CancellationToken.None);

    [Fact]
    public async Task A_new_tenant_is_active_stored_published_and_committed_once()
    {
        var s = Create();
        var created = await CreateAsync(s, "acme", "Acme");
        var row = Assert.Single(s.Store.Rows);
        Assert.Equal((created.Id, "acme", "Acme", TenantStatus.Active), (row.Id, row.Slug, row.Name, row.Status));
        Assert.Equal(1, s.Unit.Commits);
        var (type, data) = Assert.Single(s.Outbox.Published);
        Assert.Equal(TenantEvents.Created, type);
        Assert.Equal(new TenantCreatedData(created.Id, "acme", "Acme", false), data);
        Assert.Equal(created.Id, Assert.Single(s.Cache.Calls).Id);
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("Acme")]
    [InlineData("-acme")]
    [InlineData("acme-")]
    [InlineData("ac me")]
    [InlineData("acme_corp")]
    public async Task A_slug_that_is_not_a_dns_label_is_refused_and_nothing_is_stored(string slug)
    {
        var s = Create();
        await Assert.ThrowsAsync<EolentValidationException>(() => CreateAsync(s, slug));
        Assert.Empty(s.Store.Rows);
        Assert.Equal(0, s.Unit.Commits);
    }

    [Fact]
    public async Task A_slug_of_sixty_three_characters_is_accepted_and_sixty_four_is_not()
    {
        var s = Create();
        await CreateAsync(s, new string('a', 63));
        await Assert.ThrowsAsync<EolentValidationException>(() => CreateAsync(s, new string('a', 64)));
    }

    [Fact]
    public async Task A_name_that_is_empty_is_refused()
    {
        var s = Create();
        await Assert.ThrowsAsync<EolentValidationException>(() => CreateAsync(s, "acme", "  "));
    }

    [Fact]
    public async Task A_reserved_label_is_refused_as_an_invalid_slug()
    {
        var s = Create();
        var failure = await Assert.ThrowsAsync<EolentValidationException>(() => CreateAsync(s, "api"));
        Assert.Equal("slug", failure.Items.Single().BodyPath);
    }

    [Fact]
    public async Task A_slug_another_tenant_has_is_a_conflict_that_names_it()
    {
        var s = Create();
        await CreateAsync(s, "acme");
        var failure = await Assert.ThrowsAsync<EolentException>(() => CreateAsync(s, "acme"));
        Assert.Equal((TenantService.SlugTaken, 409), (failure.Code, failure.Status));
        Assert.Equal("acme", failure.Arguments["slug"]);
        Assert.Single(s.Store.Rows);
    }

    [Fact]
    public async Task A_unique_index_violation_that_gets_past_the_check_is_the_same_conflict()
    {
        var s = Create();
        s.Unit.FailWith = new UniqueViolationException();
        var failure = await Assert.ThrowsAsync<EolentException>(() => CreateAsync(s, "acme"));
        Assert.Equal(TenantService.SlugTaken, failure.Code);
    }

    [Fact]
    public async Task The_first_administrator_waits_in_the_pending_table_and_never_enters_the_event()
    {
        var s = Create();
        var created = await CreateAsync(s, "acme", administrator: "Boss@Example.COM");
        var (_, data) = Assert.Single(s.Outbox.Published);
        Assert.Equal(new TenantCreatedData(created.Id, "acme", "A tenant", true), data);
        Assert.DoesNotContain("boss", data.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("boss@example.com", await s.Service.FindAsync(created.Id, CancellationToken.None));
    }

    [Fact]
    public async Task An_administrator_address_that_is_not_an_address_is_refused()
    {
        var s = Create();
        await Assert.ThrowsAsync<EolentValidationException>(() => CreateAsync(s, "acme", administrator: "not an address"));
        Assert.Empty(s.Store.Rows);
    }

    [Fact]
    public async Task Completing_the_handover_deletes_the_address_and_completing_again_changes_nothing()
    {
        var s = Create();
        var created = await CreateAsync(s, "acme", administrator: "boss@example.com");
        await s.Service.CompleteAsync(created.Id, CancellationToken.None);
        Assert.Null(await s.Service.FindAsync(created.Id, CancellationToken.None));
        var commits = s.Unit.Commits;
        await s.Service.CompleteAsync(created.Id, CancellationToken.None);
        Assert.Equal(commits, s.Unit.Commits);
    }

    [Fact]
    public async Task An_address_older_than_its_lifetime_is_not_handed_over_and_is_deleted_by_the_next_create()
    {
        var s = Create();
        var created = await CreateAsync(s, "acme", administrator: "boss@example.com");
        s.Clock.Now = s.Clock.Now.AddHours(25);
        Assert.Null(await s.Service.FindAsync(created.Id, CancellationToken.None));
        await CreateAsync(s, "globex", administrator: "other@example.com");
        Assert.Equal("globex", s.Store.Rows.Single(r => r.Id == Assert.Single(s.Store.Pending).Id).Slug);
    }

    [Fact]
    public async Task A_rename_changes_the_name_publishes_once_and_invalidates_the_cache()
    {
        var s = Create();
        var tenant = await CreateAsync(s, "acme", "Acme");
        s.Outbox.Clear();
        s.Cache.Calls.Clear();
        await s.Service.UpdateAsync(tenant, new UpdateTenant { Name = "Acme Corp" }, CancellationToken.None);
        Assert.Equal("Acme Corp", tenant.Name);
        var (type, _) = Assert.Single(s.Outbox.Published);
        Assert.Equal(TenantEvents.Updated, type);
        Assert.Equal(tenant.Id, Assert.Single(s.Cache.Calls).Id);
    }

    [Fact]
    public async Task A_change_that_changes_nothing_commits_and_publishes_nothing()
    {
        var s = Create();
        var tenant = await CreateAsync(s, "acme", "Acme");
        s.Outbox.Clear();
        var commits = s.Unit.Commits;
        await s.Service.UpdateAsync(tenant, new UpdateTenant { Name = "Acme", Slug = "acme" }, CancellationToken.None);
        Assert.Empty(s.Outbox.Published);
        Assert.Equal(commits, s.Unit.Commits);
    }

    [Fact]
    public async Task A_slug_change_releases_the_old_slug_and_invalidates_the_old_and_the_new_one()
    {
        var s = Create();
        var tenant = await CreateAsync(s, "acme");
        s.Cache.Calls.Clear();
        await s.Service.UpdateAsync(tenant, new UpdateTenant { Slug = "acme-corp" }, CancellationToken.None);
        Assert.Equal("acme-corp", tenant.Slug);
        Assert.Equal("acme", Assert.Single(s.Store.Released).Slug);
        var call = Assert.Single(s.Cache.Calls);
        Assert.Equal(["acme", "acme-corp"], call.Slugs.Order().ToArray());
    }

    [Fact]
    public async Task A_released_slug_is_unavailable_to_another_tenant_during_the_cooldown_and_free_after_it()
    {
        var s = Create();
        var tenant = await CreateAsync(s, "acme");
        await s.Service.UpdateAsync(tenant, new UpdateTenant { Slug = "acme-corp" }, CancellationToken.None);
        var failure = await Assert.ThrowsAsync<EolentException>(() => CreateAsync(s, "acme"));
        Assert.Equal(TenantService.SlugTaken, failure.Code);

        s.Clock.Now = s.Clock.Now.AddSeconds(61);
        var taker = await CreateAsync(s, "acme");
        Assert.Equal("acme", taker.Slug);
        Assert.Empty(s.Store.Released);
    }

    [Fact]
    public async Task The_tenant_that_released_a_slug_may_take_it_back_at_once()
    {
        var s = Create();
        var tenant = await CreateAsync(s, "acme");
        await s.Service.UpdateAsync(tenant, new UpdateTenant { Slug = "acme-corp" }, CancellationToken.None);
        await s.Service.UpdateAsync(tenant, new UpdateTenant { Slug = "acme" }, CancellationToken.None);
        Assert.Equal("acme", tenant.Slug);
        Assert.Equal("acme-corp", Assert.Single(s.Store.Released).Slug);
    }

    [Fact]
    public async Task Taking_a_slug_of_another_tenant_by_a_rename_is_a_conflict()
    {
        var s = Create();
        await CreateAsync(s, "acme");
        var other = await CreateAsync(s, "globex");
        var failure = await Assert.ThrowsAsync<EolentException>(() => s.Service.UpdateAsync(other, new UpdateTenant { Slug = "acme" }, CancellationToken.None));
        Assert.Equal(TenantService.SlugTaken, failure.Code);
        Assert.Equal("globex", other.Slug);
    }

    [Fact]
    public async Task Suspending_twice_publishes_one_event_and_reactivating_clears_the_time()
    {
        var s = Create();
        var tenant = await CreateAsync(s, "acme");
        s.Outbox.Clear();
        await s.Service.SuspendAsync(tenant, CancellationToken.None);
        await s.Service.SuspendAsync(tenant, CancellationToken.None);
        Assert.Equal(TenantStatus.Suspended, tenant.Status);
        Assert.NotNull(tenant.SuspendedAt);
        Assert.Equal(TenantEvents.Suspended, Assert.Single(s.Outbox.Published).Type);

        s.Outbox.Clear();
        await s.Service.ReactivateAsync(tenant, CancellationToken.None);
        await s.Service.ReactivateAsync(tenant, CancellationToken.None);
        Assert.Equal(TenantStatus.Active, tenant.Status);
        Assert.Null(tenant.SuspendedAt);
        Assert.Equal(TenantEvents.Reactivated, Assert.Single(s.Outbox.Published).Type);
    }

    [Fact]
    public async Task A_tenant_that_does_not_exist_is_not_found()
    {
        var s = Create();
        var failure = await Assert.ThrowsAsync<EolentException>(() => s.Service.GetRequiredAsync(Guid.NewGuid(), CancellationToken.None));
        Assert.Equal(404, failure.Status);
    }

    [Fact]
    public async Task The_lookup_returns_a_summary_with_the_suspended_flag_and_refuses_too_many_ids()
    {
        var s = Create();
        var tenant = await CreateAsync(s, "acme", "Acme");
        await s.Service.SuspendAsync(tenant, CancellationToken.None);
        var summary = await s.Service.GetAsync(tenant.Id, CancellationToken.None);
        Assert.Equal(new TenantSummary(tenant.Id, "acme", "Acme", true), summary);
        Assert.Null(await s.Service.GetAsync(Guid.NewGuid(), CancellationToken.None));
        var tooMany = Enumerable.Range(0, ITenantLookup.MaxItems + 1).Select(static _ => Guid.NewGuid()).ToList();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => s.Service.GetManyAsync(tooMany, CancellationToken.None));
    }

    [Fact]
    public void The_cooldown_follows_the_cache_duration_and_a_value_below_it_is_a_problem()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), new TenantsOptions().EffectiveSlugReuseCooldown);
        Assert.Equal(TimeSpan.FromSeconds(90), new TenantsOptions { DirectoryCacheDuration = TimeSpan.FromSeconds(60) }.EffectiveSlugReuseCooldown);
        Assert.Empty(new TenantsOptions().Problems());
        Assert.Single(new TenantsOptions { DirectoryCacheDuration = TimeSpan.FromSeconds(61) }.Problems());
        Assert.Single(new TenantsOptions { SlugReuseCooldown = TimeSpan.FromSeconds(35) }.Problems());
        Assert.Single(new TenantsOptions { PendingAdministratorLifetime = TimeSpan.Zero }.Problems());
    }
}

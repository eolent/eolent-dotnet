using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Tenants;
using Eolent.Tenants.Application;
using Eolent.Tenants.Domain;
using Eolent.Tenants.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Tenants.Tests;

/// <summary>The tenant directory: what resolution asks on every request, with its short cache, its invalidation and its failure behaviour.</summary>
public sealed class DirectoryTests
{
    /// <summary>A store whose reads are counted and can be held, so a test can change a tenant while a read is running.</summary>
    private sealed class ProbeStore : MemoryStore, ITenantStore
    {
        public int Reads { get; set; }

        public Exception? FailWith { get; set; }

        public TaskCompletionSource? Gate { get; set; }

        public TaskCompletionSource? Entered { get; set; }

        async Task<Tenant?> ITenantStore.GetAsync(Guid id, CancellationToken cancellationToken)
        {
            var found = Rows.SingleOrDefault(r => r.Id == id);
            await HoldAsync();
            return found;
        }

        async Task<Tenant?> ITenantStore.FindBySlugAsync(string slug, CancellationToken cancellationToken)
        {
            var found = Rows.SingleOrDefault(r => r.Slug == slug);
            await HoldAsync();
            return found;
        }

        private async Task HoldAsync()
        {
            Reads++;
            if (FailWith is { } failure)
            {
                throw failure;
            }

            if (Gate is { } gate)
            {
                Entered?.TrySetResult();
                await gate.Task;
            }
        }
    }

    private sealed record Setup(TenantDirectory Directory, ProbeStore Store, Clock Clock);

    private static Setup Create(TimeSpan? cache = null)
    {
        var store = new ProbeStore();
        var services = new ServiceCollection();
        services.AddScoped<ITenantStore>(_ => store);
        var clock = new Clock();
        var directory = new TenantDirectory(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), new TenantsOptions { DirectoryCacheDuration = cache ?? TimeSpan.FromSeconds(10) }, clock);
        return new Setup(directory, store, clock);
    }

    private static Tenant Row(string slug, TenantStatus status = TenantStatus.Active) => new() { Id = Guid.CreateVersion7(), Slug = slug, Name = slug, Status = status };

    [Fact]
    public async Task A_tenant_is_found_by_id_and_by_slug_with_one_read_for_both_until_the_cache_expires()
    {
        var s = Create();
        var tenant = Row("acme");
        s.Store.Rows.Add(tenant);

        var byId = await s.Directory.FindByIdAsync(tenant.Id, default);
        Assert.Equal(new TenantInfo(tenant.Id, "acme", TenantStatus.Active, "acme"), byId);
        Assert.Equal(byId, await s.Directory.FindBySlugAsync("acme", default));
        Assert.Equal(1, s.Store.Reads);

        s.Clock.Now = s.Clock.Now.AddSeconds(11);
        await s.Directory.FindByIdAsync(tenant.Id, default);
        Assert.Equal(2, s.Store.Reads);
    }

    [Fact]
    public async Task An_unknown_tenant_is_null_and_remembered_for_two_seconds()
    {
        var s = Create();
        Assert.Null(await s.Directory.FindBySlugAsync("nobody", default));
        Assert.Null(await s.Directory.FindBySlugAsync("nobody", default));
        Assert.Equal(1, s.Store.Reads);

        s.Clock.Now = s.Clock.Now.AddSeconds(3);
        Assert.Null(await s.Directory.FindBySlugAsync("nobody", default));
        Assert.Equal(2, s.Store.Reads);
    }

    [Fact]
    public async Task A_cache_duration_of_zero_reads_every_time_and_sees_a_suspension_on_the_next_request()
    {
        var s = Create(TimeSpan.Zero);
        var tenant = Row("acme");
        s.Store.Rows.Add(tenant);
        Assert.Equal(TenantStatus.Active, (await s.Directory.FindByIdAsync(tenant.Id, default))!.Status);
        tenant.Status = TenantStatus.Suspended;
        Assert.Equal(TenantStatus.Suspended, (await s.Directory.FindByIdAsync(tenant.Id, default))!.Status);
        Assert.Equal(2, s.Store.Reads);
    }

    [Fact]
    public async Task Invalidating_a_tenant_drops_its_id_and_its_old_and_new_slug()
    {
        var s = Create();
        var tenant = Row("acme");
        s.Store.Rows.Add(tenant);
        await s.Directory.FindBySlugAsync("acme", default);

        // A rename: the old slug is now another tenant's (after the cooldown), the new one is this tenant's.
        tenant.Slug = "acme-corp";
        s.Directory.Invalidate(tenant.Id, "acme", "acme-corp");
        Assert.Null(await s.Directory.FindBySlugAsync("acme", default));
        Assert.Equal(tenant.Id, (await s.Directory.FindBySlugAsync("acme-corp", default))!.Id);
        Assert.Equal(tenant.Id, (await s.Directory.FindByIdAsync(tenant.Id, default))!.Id);
    }

    [Fact]
    public async Task A_remembered_miss_is_dropped_when_the_tenant_is_created()
    {
        var s = Create();
        Assert.Null(await s.Directory.FindBySlugAsync("acme", default));
        var tenant = Row("acme");
        s.Store.Rows.Add(tenant);
        s.Directory.Invalidate(tenant.Id, "acme");
        Assert.NotNull(await s.Directory.FindBySlugAsync("acme", default));
    }

    [Fact]
    public async Task A_read_that_began_before_a_change_cannot_put_its_stale_result_back()
    {
        var s = Create();
        var tenant = Row("acme");
        s.Store.Rows.Add(tenant);
        s.Store.Gate = new TaskCompletionSource();
        s.Store.Entered = new TaskCompletionSource();

        // The read has loaded the tenant as active and waits; the tenant is suspended and invalidated; then the read finishes.
        var read = s.Directory.FindByIdAsync(tenant.Id, default);
        await s.Store.Entered.Task;
        tenant.Status = TenantStatus.Suspended;
        s.Directory.Invalidate(tenant.Id, "acme");
        s.Store.Gate.SetResult();
        await read;

        s.Store.Gate = null;
        Assert.Equal(TenantStatus.Suspended, (await s.Directory.FindByIdAsync(tenant.Id, default))!.Status);
    }

    [Fact]
    public async Task A_failing_store_fails_the_lookup_and_caches_nothing()
    {
        var s = Create();
        var tenant = Row("acme");
        s.Store.Rows.Add(tenant);
        s.Store.FailWith = new InvalidOperationException("database down");
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Directory.FindByIdAsync(tenant.Id, default));

        s.Store.FailWith = null;
        Assert.NotNull(await s.Directory.FindByIdAsync(tenant.Id, default));
    }

    [Fact]
    public async Task A_stream_of_distinct_unknown_slugs_cannot_grow_the_cache_without_bound()
    {
        var s = Create();
        for (var i = 0; i < TenantDirectory.MaxEntries + 500; i++)
        {
            await s.Directory.FindBySlugAsync("unknown-" + i, default);
            Assert.True(s.Directory.Count <= TenantDirectory.MaxEntries);
        }

        // Entries that expired are swept first, so fresh ones survive a sweep when there are enough expired ones.
        s.Clock.Now = s.Clock.Now.AddSeconds(3);
        await s.Directory.FindBySlugAsync("after-the-sweep", default);
        Assert.True(s.Directory.Count < TenantDirectory.MaxEntries);
    }
}

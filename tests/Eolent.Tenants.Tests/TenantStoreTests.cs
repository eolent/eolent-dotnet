using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Tenants;
using Eolent.Tenants.Application;
using Eolent.Tenants.Domain;
using Eolent.Tenants.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Tenants.Tests;

/// <summary>
/// The store over the data layer, on the in-memory provider: paging, filters, lookups by slug. The in-memory provider enforces no unique index, so what the database itself enforces is tested on a real
/// database in the repository's data tests. The tenants module is host-level: no tenant context is needed to read or write its tables.
/// </summary>
public sealed class TenantStoreTests
{
    private sealed class TestContext(DbContextOptions<TestContext> options, ITenantContext tenant, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, null, models);

    private static TestContext Create(string database)
        => new(new DbContextOptionsBuilder<TestContext>().UseInMemoryDatabase(database).Options, new AmbientTenantContext(), [new TenantsModel()]);

    private static async Task AddAsync(string database, string slug, string name, DateTimeOffset at, TenantStatus status = TenantStatus.Active)
    {
        await using var context = Create(database);
        new EfTenantStore(context).Add(new Tenant { Id = Guid.CreateVersion7(), Slug = slug, Name = name, Status = status, CreatedAt = at, UpdatedAt = at });
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task A_tenant_is_found_by_id_and_by_slug_and_the_data_layer_stamps_the_version()
    {
        var database = Guid.NewGuid().ToString();
        await AddAsync(database, "acme", "Acme", DateTimeOffset.UtcNow);
        await AddAsync(database, "globex", "Globex", DateTimeOffset.UtcNow);

        await using var context = Create(database);
        var store = new EfTenantStore(context);
        var found = await store.FindBySlugAsync("acme", CancellationToken.None);
        Assert.NotNull(found);
        Assert.Equal("Acme", found.Name);
        Assert.False(string.IsNullOrEmpty(found.Version));
        Assert.Equal(found.Id, (await store.GetAsync(found.Id, CancellationToken.None))!.Id);
        Assert.Null(await store.FindBySlugAsync("nobody", CancellationToken.None));
        Assert.Null(await store.GetAsync(Guid.NewGuid(), CancellationToken.None));
        Assert.Equal(2, (await store.GetManyAsync([found.Id, Guid.NewGuid()], CancellationToken.None)).Count + 1);
    }

    [Fact]
    public async Task The_active_tenant_list_leaves_out_suspended_tenants()
    {
        var database = Guid.NewGuid().ToString();
        await AddAsync(database, "acme", "Acme", DateTimeOffset.UtcNow);
        await AddAsync(database, "globex", "Globex", DateTimeOffset.UtcNow, TenantStatus.Suspended);

        await using var context = Create(database);
        var active = await new EfActiveTenantList(context).ListActiveAsync(CancellationToken.None);

        Assert.Equal((await new EfTenantStore(context).FindBySlugAsync("acme", CancellationToken.None))!.Id, Assert.Single(active));
    }

    [Fact]
    public async Task A_list_is_newest_first_and_a_position_continues_after_the_last_item()
    {
        var database = Guid.NewGuid().ToString();
        var start = DateTimeOffset.UtcNow;
        for (var i = 0; i < 5; i++)
        {
            await AddAsync(database, $"tenant-{i}", $"Item {i}", start.AddMinutes(i));
        }

        await using var context = Create(database);
        var store = new EfTenantStore(context);
        var first = await store.ListAsync(2, null, null, null, CancellationToken.None);
        Assert.Equal(["Item 4", "Item 3"], first.Items.Select(static e => e.Name));
        Assert.True(first.HasMore);
        var last = first.Items[^1];
        var second = await store.ListAsync(2, new TenantPosition(last.CreatedAt, last.Id), null, null, CancellationToken.None);
        Assert.Equal(["Item 2", "Item 1"], second.Items.Select(static e => e.Name));
        var third = await store.ListAsync(2, new TenantPosition(second.Items[^1].CreatedAt, second.Items[^1].Id), null, null, CancellationToken.None);
        Assert.Equal(["Item 0"], third.Items.Select(static e => e.Name));
        Assert.False(third.HasMore);
    }

    [Fact]
    public async Task The_status_filter_applies_to_the_list_the_count_and_the_search()
    {
        var database = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow;
        await AddAsync(database, "acme", "Acme", now);
        await AddAsync(database, "acme-old", "Acme Old", now.AddMinutes(1), TenantStatus.Suspended);
        await AddAsync(database, "globex", "Globex", now.AddMinutes(2));

        await using var context = Create(database);
        var store = new EfTenantStore(context);
        Assert.Equal(["Globex", "Acme"], (await store.ListAsync(10, null, TenantStatus.Active, null, CancellationToken.None)).Items.Select(static e => e.Name));
        Assert.Equal(["Acme Old"], (await store.ListAsync(10, null, TenantStatus.Suspended, null, CancellationToken.None)).Items.Select(static e => e.Name));
        Assert.Equal((3, 1), (await store.CountAsync(null, null, CancellationToken.None), await store.CountAsync(TenantStatus.Suspended, null, CancellationToken.None)));
        Assert.Equal(["Acme Old", "Acme"], (await store.ListAsync(10, null, null, "acme", CancellationToken.None)).Items.Select(static e => e.Name));
        Assert.Equal(["Acme Old", "Acme"], (await store.ListAsync(10, null, null, "ACME", CancellationToken.None)).Items.Select(static e => e.Name));
        Assert.Equal(["Acme"], (await store.ListAsync(10, null, TenantStatus.Active, "acme", CancellationToken.None)).Items.Select(static e => e.Name));
        Assert.Equal(2, await store.CountAsync(null, "Acme", CancellationToken.None));
    }

    [Fact]
    public async Task Released_slugs_and_pending_administrators_can_be_added_found_and_removed()
    {
        var database = Guid.NewGuid().ToString();
        var tenant = Guid.CreateVersion7();
        var at = DateTimeOffset.UtcNow;
        await using (var context = Create(database))
        {
            var store = new EfTenantStore(context);
            store.AddReleased(new ReleasedSlug { Slug = "old", TenantId = tenant, ReleasedAt = at });
            store.AddPendingAdministrator(new PendingAdministrator { Id = tenant, Email = "boss@example.com", CreatedAt = at.AddDays(-2) });
            await context.SaveChangesAsync();
        }

        await using (var context = Create(database))
        {
            var store = new EfTenantStore(context);
            Assert.Equal(tenant, (await store.GetReleasedAsync("old", CancellationToken.None))!.TenantId);
            Assert.Null(await store.GetReleasedAsync("other", CancellationToken.None));
            Assert.Equal("boss@example.com", (await store.GetPendingAdministratorAsync(tenant, CancellationToken.None))!.Email);
            Assert.Single(await store.GetExpiredPendingAdministratorsAsync(at.AddDays(-1), CancellationToken.None));
            Assert.Empty(await store.GetExpiredPendingAdministratorsAsync(at.AddDays(-3), CancellationToken.None));
            store.RemoveReleased((await store.GetReleasedAsync("old", CancellationToken.None))!);
            store.RemovePendingAdministrator((await store.GetPendingAdministratorAsync(tenant, CancellationToken.None))!);
            await context.SaveChangesAsync();
        }

        await using (var context = Create(database))
        {
            var store = new EfTenantStore(context);
            Assert.Null(await store.GetReleasedAsync("old", CancellationToken.None));
            Assert.Null(await store.GetPendingAdministratorAsync(tenant, CancellationToken.None));
        }
    }
}

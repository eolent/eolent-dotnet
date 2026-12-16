using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Tenants;
using AppPrefix.ModuleName.Domain;
using AppPrefix.ModuleName.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AppPrefix.ModuleName.Tests;

/// <summary>
/// The store over the data layer, on the in-memory provider: tenant isolation and keyset paging. The in-memory provider enforces no unique index or transaction, so what the database itself
/// enforces is tested on a real database in the repository's data tests.
/// </summary>
public sealed class EntityNameStoreTests
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    private sealed class TestContext(DbContextOptions<TestContext> options, ITenantContext tenant, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, null, models);

    private static TestContext Create(string database)
        => new(new DbContextOptionsBuilder<TestContext>().UseInMemoryDatabase(database).Options, new AmbientTenantContext(), [new EntityNameModel()]);

    private static async Task AddAsync(string database, Guid tenant, string name, DateTimeOffset at)
    {
        using var scope = AmbientTenantContext.Use(tenant);
        await using var context = Create(database);
        var store = new EfEntityNameStore(context);
        store.Add(new EntityName { Id = Guid.CreateVersion7(), Name = name, CreatedAt = at, UpdatedAt = at });
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task A_tenant_sees_only_its_own_rows_and_the_data_layer_stamps_the_tenant_and_the_version()
    {
        var database = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow;
        await AddAsync(database, TenantA, "Alpha", now);
        await AddAsync(database, TenantB, "Beta", now);

        using var scope = AmbientTenantContext.Use(TenantA);
        await using var context = Create(database);
        var found = Assert.Single(await new EfEntityNameStore(context).SearchAsync(string.Empty, 10, CancellationToken.None));
        Assert.Equal("Alpha", found.Name);
        Assert.Equal(TenantA, found.TenantId);
        Assert.False(string.IsNullOrEmpty(found.Version));
        Assert.Null(await new EfEntityNameStore(context).GetAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task A_list_is_newest_first_and_a_position_continues_after_the_last_item()
    {
        var database = Guid.NewGuid().ToString();
        var start = DateTimeOffset.UtcNow;
        for (var i = 0; i < 5; i++)
        {
            await AddAsync(database, TenantA, $"Item {i}", start.AddMinutes(i));
        }

        using var scope = AmbientTenantContext.Use(TenantA);
        await using var context = Create(database);
        var store = new EfEntityNameStore(context);
        var first = await store.ListAsync(2, null, null, CancellationToken.None);
        Assert.Equal(["Item 4", "Item 3"], first.Items.Select(static e => e.Name));
        Assert.True(first.HasMore);
        var last = first.Items[^1];
        var second = await store.ListAsync(2, new AppPrefix.ModuleName.Application.EntityNamePosition(last.CreatedAt, last.Id), null, CancellationToken.None);
        Assert.Equal(["Item 2", "Item 1"], second.Items.Select(static e => e.Name));
        var third = await store.ListAsync(2, new AppPrefix.ModuleName.Application.EntityNamePosition(second.Items[^1].CreatedAt, second.Items[^1].Id), null, CancellationToken.None);
        Assert.Equal(["Item 0"], third.Items.Select(static e => e.Name));
        Assert.False(third.HasMore);
    }

    [Fact]
    public async Task A_filter_of_id_keeps_the_rows_with_one_of_the_ids()
    {
        var database = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow;
        foreach (var name in new[] { "One", "Two", "Three" })
        {
            await AddAsync(database, TenantA, name, now);
        }

        using var scope = AmbientTenantContext.Use(TenantA);
        await using var context = Create(database);
        var store = new EfEntityNameStore(context);
        var rows = (await store.ListAsync(10, null, null, CancellationToken.None)).Items;
        Guid[] ids = [.. rows.Where(static e => e.Name != "Two").Select(static e => e.Id), Guid.NewGuid()];
        Assert.Equal(["One", "Three"], (await store.ListAsync(10, null, ids, CancellationToken.None)).Items.Select(static e => e.Name).Order(StringComparer.Ordinal));
        Assert.Equal(2, await store.CountAsync(ids, CancellationToken.None));
    }
}

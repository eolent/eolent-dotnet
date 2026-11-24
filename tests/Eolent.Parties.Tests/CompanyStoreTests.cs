using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Tenants;
using Eolent.Parties.Application;
using Eolent.Parties.Domain;
using Eolent.Parties.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Parties.Tests;

/// <summary>
/// The store over the data layer, on the in-memory provider: tenant isolation and keyset paging. The in-memory provider enforces no unique index or transaction, so what the database itself
/// enforces is tested on a real database in the repository's data tests (the Parties data contract).
/// </summary>
public sealed class CompanyStoreTests
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    private sealed class TestContext(DbContextOptions<TestContext> options, ITenantContext tenant, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, null, models);

    private static TestContext Create(string database)
        => new(new DbContextOptionsBuilder<TestContext>().UseInMemoryDatabase(database).Options, new AmbientTenantContext(), [new PartiesModel()]);

    private static async Task AddAsync(string database, Guid tenant, string name, DateTimeOffset at)
    {
        using var scope = AmbientTenantContext.Use(tenant);
        await using var context = Create(database);
        var store = new EfCompanyStore(context);
        store.Add(new Company { Id = Guid.CreateVersion7(), Name = name, CreatedAt = at, UpdatedAt = at });
        await context.SaveChangesAsync();
    }

    [Fact]
    [Trait("requirement", "C5")]
    public async Task A_tenant_sees_only_its_own_rows_and_the_data_layer_stamps_the_tenant_and_the_version()
    {
        var database = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow;
        await AddAsync(database, TenantA, "Alpha", now);
        await AddAsync(database, TenantB, "Beta", now);

        using var scope = AmbientTenantContext.Use(TenantA);
        await using var context = Create(database);
        var found = Assert.Single(await new EfCompanyStore(context).SearchAsync(string.Empty, 10, false, CancellationToken.None));
        Assert.Equal("Alpha", found.Name);
        Assert.Equal(TenantA, found.TenantId);
        Assert.False(string.IsNullOrEmpty(found.Version));
        Assert.Null(await new EfCompanyStore(context).GetAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "C1")]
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
        var store = new EfCompanyStore(context);
        var first = await store.ListAsync(2, null, false, CancellationToken.None);
        Assert.Equal(["Item 4", "Item 3"], first.Items.Select(static e => e.Name));
        Assert.True(first.HasMore);
        var last = first.Items[^1];
        var second = await store.ListAsync(2, new CompanyPosition(last.CreatedAt, last.Id), false, CancellationToken.None);
        Assert.Equal(["Item 2", "Item 1"], second.Items.Select(static e => e.Name));
        var third = await store.ListAsync(2, new CompanyPosition(second.Items[^1].CreatedAt, second.Items[^1].Id), false, CancellationToken.None);
        Assert.Equal(["Item 0"], third.Items.Select(static e => e.Name));
        Assert.False(third.HasMore);
        Assert.Equal(5, await store.CountAsync(false, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "C5")]
    public async Task A_company_with_addresses_is_loaded_with_them_and_another_tenant_cannot_load_it()
    {
        var database = Guid.NewGuid().ToString();
        Guid id;
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var context = Create(database);
            var company = new Company { Id = Guid.CreateVersion7(), Name = "Alpha", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
            var address = new CompanyAddress { Id = Guid.CreateVersion7(), CompanyId = company.Id, Type = AddressTypes.Postal, Line1 = "x", City = "y", Country = "CZ", CreatedAt = DateTimeOffset.UtcNow };
            address.SetPrimary(true);
            company.Addresses.Add(address);
            new EfCompanyStore(context).Add(company);
            await context.SaveChangesAsync();
            id = company.Id;
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var context = Create(database);
            var loaded = await new EfCompanyStore(context).GetAsync(id, CancellationToken.None);
            Assert.Equal(TenantA, Assert.Single(loaded!.Addresses).TenantId);
            Assert.True(loaded.Addresses[0].IsPrimary);
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var context = Create(database);
            Assert.Null(await new EfCompanyStore(context).GetAsync(id, CancellationToken.None));
        }
    }

    [Fact]
    [Trait("requirement", "C2")]
    public async Task A_list_item_carries_its_addresses()
    {
        var database = Guid.NewGuid().ToString();
        using var scope = AmbientTenantContext.Use(TenantA);
        await using (var context = Create(database))
        {
            var company = new Company { Id = Guid.CreateVersion7(), Name = "Alpha", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
            var address = new CompanyAddress { Id = Guid.CreateVersion7(), CompanyId = company.Id, Type = AddressTypes.Postal, Line1 = "x", City = "y", Country = "CZ", CreatedAt = DateTimeOffset.UtcNow };
            address.SetPrimary(true);
            company.Addresses.Add(address);
            new EfCompanyStore(context).Add(company);
            await context.SaveChangesAsync();
        }

        await using var read = Create(database);
        var page = await new EfCompanyStore(read).ListAsync(10, null, false, CancellationToken.None);
        Assert.Single(Assert.Single(page.Items).Addresses);
    }
}

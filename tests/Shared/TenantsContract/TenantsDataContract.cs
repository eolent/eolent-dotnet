using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Data.Contract;
using Eolent.Kernel.Tenants;
using Eolent.Tenants.Application;
using Eolent.Tenants.Domain;
using Eolent.Tenants.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Tenants.DataContract;

/// <summary>
/// What the database itself enforces for the tenants module, run on each real provider: the unique slug (the arbiter of two creates that race past the check), the unique released slug, the store's queries
/// translating, and that the module's tables need no tenant context (the tenants module is host-level).
/// </summary>
public abstract class TenantsDataContract
{
    /// <summary>Configures the provider for the database called <paramref name="database"/>, creating the database and its schema when the provider needs it.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private sealed class TenantsContext(DbContextOptions<TenantsContext> options, ITenantContext tenant, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, null, models);

    private TenantsContext Context(string database)
    {
        var builder = new DbContextOptionsBuilder<TenantsContext>();
        UseProvider(builder, database);
        return new TenantsContext(builder.Options, new AmbientTenantContext(), [new TenantsModel()]);
    }

    private static Tenant NewTenant(string slug, string name = "A tenant", DateTimeOffset? at = null, TenantStatus status = TenantStatus.Active)
    {
        var now = at ?? DateTimeOffset.UtcNow;
        return new Tenant { Id = Guid.CreateVersion7(), Slug = slug, Name = name, Status = status, CreatedAt = now, UpdatedAt = now };
    }

    [Fact]
    public async Task A_slug_is_unique_and_the_index_refuses_a_second_tenant_with_it()
    {
        var database = Guid.NewGuid().ToString();
        await using (var db = Context(database))
        {
            db.Add(NewTenant("acme"));
            await db.SaveChangesAsync();
        }

        await using (var db = Context(database))
        {
            db.Add(NewTenant("acme", "Duplicate"));
            await Rejects.SaveAsync(() => db.SaveChangesAsync());
        }

        await using (var db = Context(database))
        {
            Assert.Equal(1, await db.Set<Tenant>().CountAsync());
        }
    }

    [Fact]
    public async Task The_tables_of_the_module_work_with_no_tenant_context_and_the_version_is_stamped()
    {
        var database = Guid.NewGuid().ToString();
        await using (var db = Context(database))
        {
            db.Add(NewTenant("globex", "Globex"));
            db.Add(new ReleasedSlug { Slug = "old-globex", TenantId = Guid.CreateVersion7(), ReleasedAt = DateTimeOffset.UtcNow });
            db.Add(new PendingAdministrator { Id = Guid.CreateVersion7(), Email = "boss@example.com", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        await using (var db = Context(database))
        {
            var store = new EfTenantStore(db);
            var tenant = await store.FindBySlugAsync("globex", default);
            Assert.NotNull(tenant);
            Assert.False(string.IsNullOrEmpty(tenant.Version));
            Assert.NotNull(await store.GetReleasedAsync("old-globex", default));
            Assert.Single(await store.GetExpiredPendingAdministratorsAsync(DateTimeOffset.UtcNow.AddMinutes(1), default));
        }
    }

    [Fact]
    public async Task A_released_slug_is_unique_too()
    {
        var database = Guid.NewGuid().ToString();
        await using (var db = Context(database))
        {
            db.Add(new ReleasedSlug { Slug = "old", TenantId = Guid.CreateVersion7(), ReleasedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        await using (var db = Context(database))
        {
            db.Add(new ReleasedSlug { Slug = "old", TenantId = Guid.CreateVersion7(), ReleasedAt = DateTimeOffset.UtcNow });
            await Rejects.SaveAsync(() => db.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task Paging_filtering_and_searching_translate_on_the_provider()
    {
        var database = Guid.NewGuid().ToString();
        var start = DateTimeOffset.UtcNow;
        await using (var db = Context(database))
        {
            for (var i = 0; i < 5; i++)
            {
                db.Add(NewTenant($"tenant-{i}", $"Item {i}", start.AddMinutes(i), i == 1 ? TenantStatus.Suspended : TenantStatus.Active));
            }

            await db.SaveChangesAsync();
        }

        await using (var db = Context(database))
        {
            var store = new EfTenantStore(db);
            var first = await store.ListAsync(2, null, null, null, default);
            Assert.Equal(["Item 4", "Item 3"], first.Items.Select(static t => t.Name));
            Assert.True(first.HasMore);
            var last = first.Items[^1];
            var second = await store.ListAsync(2, new TenantPosition(last.CreatedAt, last.Id), null, null, default);
            Assert.Equal(["Item 2", "Item 1"], second.Items.Select(static t => t.Name));
            Assert.Equal(["Item 1"], (await store.ListAsync(10, null, TenantStatus.Suspended, null, default)).Items.Select(static t => t.Name));
            Assert.Equal((5, 1), (await store.CountAsync(null, null, default), await store.CountAsync(TenantStatus.Suspended, null, default)));
            Assert.Equal(["tenant-3"], (await store.ListAsync(10, null, null, "tenant-3", default)).Items.Select(static t => t.Slug));

            // The text is compared without regard to case on every database, in the name and in the slug.
            Assert.Equal(["Item 3"], (await store.ListAsync(10, null, null, "ITEM 3", default)).Items.Select(static t => t.Name));
            Assert.Equal(["Item 3"], (await store.ListAsync(10, null, null, "TENANT-3", default)).Items.Select(static t => t.Name));
            Assert.Equal(1, await store.CountAsync(null, "item 3", default));
        }
    }
}

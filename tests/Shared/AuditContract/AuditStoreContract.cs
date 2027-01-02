using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Audit.Application;
using Eolent.Audit.Domain;
using Eolent.Audit.Infrastructure;
using Eolent.Kernel.Data.Contract;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Audit.Data.Contract;

/// <summary>
/// The audit store and the log reader on a real database: the idempotent insert and its race, the refusal of another tenant's id, the column limits, long entries, and keyset paging with
/// entries of the same instant. One derived class per provider runs it. The tables come from the database fixture, which builds the schema from the model with <see cref="AuditModel"/>.
/// </summary>
public abstract class AuditStoreContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static readonly DateTimeOffset Start = new(2026, 11, 21, 9, 0, 0, TimeSpan.Zero);

    /// <summary>Configures the provider for the database called <paramref name="database"/>, creating the database and its schema when needed.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private BillingContext Context(string database)
    {
        var builder = new DbContextOptionsBuilder<BillingContext>();
        UseProvider(builder, database);
        return new BillingContext(builder.Options, new AmbientTenantContext(), null, [new AuditModel()]);
    }

    private static AuditEntry Entry(Guid? id = null, DateTimeOffset? at = null, Guid? actor = null, string kind = "create", string resourceId = "r1")
    {
        var entryId = id ?? Guid.CreateVersion7();
        return new AuditEntry
        {
            Id = entryId,
            OccurredAt = at ?? Start,
            ActorType = "user",
            ActorId = actor ?? Guid.Parse("11111111-0000-4000-8000-000000000001"),
            Kind = kind,
            Outcome = "succeeded",
            ResourceType = "Shop.Customer",
            ResourceId = resourceId,
            TraceId = new string('a', 32),
            Json = "{\"id\":\"" + entryId + "\"}",
        };
    }

    private async Task<bool> AppendAsync(string database, Guid tenant, AuditEntry entry)
    {
        using var scope = AmbientTenantContext.Use(tenant);
        await using var db = Context(database);
        return await new EfAuditStore(db).AppendAsync(entry, CancellationToken.None);
    }

    private async Task<List<AuditEntry>> AllAsync(string database, Guid tenant)
    {
        using var scope = AmbientTenantContext.Use(tenant);
        await using var db = Context(database);
        return await db.Set<AuditEntry>().AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task An_entry_is_appended_once_and_a_second_append_of_the_same_id_is_ignored()
    {
        var database = Guid.NewGuid().ToString();
        var entry = Entry();

        var first = await AppendAsync(database, TenantA, entry);
        var second = await AppendAsync(database, TenantA, Entry(entry.Id));

        Assert.True(first);
        Assert.False(second);
        Assert.Equal(entry.Id, Assert.Single(await AllAsync(database, TenantA)).Id);
    }

    [Fact]
    public async Task An_id_that_is_already_in_another_tenants_log_is_refused_and_writes_nothing()
    {
        var database = Guid.NewGuid().ToString();
        var entry = Entry();
        await AppendAsync(database, TenantA, entry);

        await Assert.ThrowsAnyAsync<Exception>(() => AppendAsync(database, TenantB, Entry(entry.Id)));

        Assert.Empty(await AllAsync(database, TenantB));
        Assert.Single(await AllAsync(database, TenantA));
    }

    [Fact]
    public async Task Two_deliveries_of_the_same_event_at_once_write_one_entry_and_neither_fails()
    {
        var database = Guid.NewGuid().ToString();

        // The fixture creates a database on first use, which is not safe to start from several tasks at once: touch it first.
        await AllAsync(database, TenantA);
        for (var round = 0; round < 5; round++)
        {
            var id = Guid.CreateVersion7();

            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => AppendAsync(database, TenantA, Entry(id)))));

            Assert.Equal(1, results.Count(static r => r));
        }

        Assert.Equal(5, (await AllAsync(database, TenantA)).Count);
    }

    [Fact]
    public async Task The_limits_of_the_columns_hold_and_a_long_entry_is_stored_whole()
    {
        var database = Guid.NewGuid().ToString();
        var longJson = "{\"changes\":\"" + new string('x', 50_000) + "\"}";
        var widest = Entry(resourceId: new string('r', Eolent.Kernel.Audit.AuditLimits.ResourceId));
        widest.Json = longJson;

        await AppendAsync(database, TenantA, widest);
        await Rejects.SaveAsync(() => AppendAsync(database, TenantA, Entry(resourceId: new string('r', Eolent.Kernel.Audit.AuditLimits.ResourceId + 1))));

        var stored = Assert.Single(await AllAsync(database, TenantA));
        Assert.Equal(longJson, stored.Json);
        Assert.Equal(Eolent.Kernel.Audit.AuditLimits.ResourceId, stored.ResourceId!.Length);
    }

    [Fact]
    public async Task Paging_by_keyset_visits_every_entry_once_in_both_orders_even_when_entries_share_an_instant()
    {
        var database = Guid.NewGuid().ToString();
        var instants = new[] { Start, Start, Start, Start.AddMinutes(1), Start.AddMinutes(1), Start.AddMinutes(2), Start.AddMinutes(2) };
        foreach (var at in instants)
        {
            await AppendAsync(database, TenantA, Entry(at: at));
        }

        foreach (var descending in new[] { true, false })
        {
            var seen = new List<Guid>();
            AuditPosition? after = null;
            for (var pages = 0; pages < 10; pages++)
            {
                AuditPage page;
                using (AmbientTenantContext.Use(TenantA))
                {
                    await using var db = Context(database);
                    page = await new EfAuditLogReader(db).ListAsync(new AuditListQuery(3, descending, new AuditFilter(), after, IncludeTotal: pages == 0), CancellationToken.None);
                }

                if (pages == 0)
                {
                    Assert.Equal(7, page.Total);
                }

                seen.AddRange(page.Items.Select(static e => e.Id));
                if (!page.HasMore)
                {
                    break;
                }

                after = new AuditPosition(page.Items[^1].OccurredAt, page.Items[^1].Id);
            }

            Assert.Equal(7, seen.Count);
            Assert.Equal(7, seen.Distinct().Count());

            // The pages follow the database's own order: the same sequence as one query without paging. The tie-break by id is translated to SQL with the same ordering as the ORDER BY.
            List<Guid> whole;
            using (AmbientTenantContext.Use(TenantA))
            {
                await using var db = Context(database);
                whole = [.. (await new EfAuditLogReader(db).ListAsync(new AuditListQuery(50, descending, new AuditFilter(), null, false), CancellationToken.None)).Items.Select(static e => e.Id)];
            }

            Assert.Equal(whole, seen);
        }
    }

    [Fact]
    public async Task The_history_of_a_record_has_its_changes_and_those_of_its_lines_in_its_tenant_newest_first_page_by_page()
    {
        var database = Guid.NewGuid().ToString();
        var created = Entry(at: Start);
        var line = Entry(at: Start.AddMinutes(1), resourceId: "line-1");
        line.ResourceType = "Shop.CustomerNote";
        line.ParentType = "Shop.Customer";
        line.ParentId = "r1";
        var updated = Entry(at: Start.AddMinutes(1), kind: "update");
        var other = Entry(at: Start.AddMinutes(2), resourceId: "r2");
        var read = Entry(at: Start.AddMinutes(3), kind: "read");
        var denied = Entry(at: Start.AddMinutes(3), kind: "update");
        denied.Outcome = "denied";
        foreach (var entry in new[] { created, line, updated, other, read, denied })
        {
            await AppendAsync(database, TenantA, entry);
        }

        await AppendAsync(database, TenantB, Entry(at: Start.AddMinutes(4)));

        using var scope = AmbientTenantContext.Use(TenantA);
        await using var db = Context(database);
        var reader = new EfRecordHistoryReader(db);
        var first = await reader.ReadAsync("Shop.Customer", "r1", 2, null, CancellationToken.None);
        var rest = await reader.ReadAsync("Shop.Customer", "r1", 2, new Eolent.Kernel.Audit.HistoryPosition(first.Items[^1].OccurredAt, first.Items[^1].Id), CancellationToken.None);

        Assert.True(first.HasMore);
        Assert.False(rest.HasMore);
        var seen = first.Items.Concat(rest.Items).Select(static e => e.Id).ToList();
        Assert.Equal(3, seen.Distinct().Count());
        Assert.Equal(created.Id, seen[^1]);
        Assert.Contains(line.Id, seen);
        Assert.Contains(updated.Id, seen);
    }

    [Fact]
    public async Task Filters_run_in_the_database_and_never_cross_tenants()
    {
        var database = Guid.NewGuid().ToString();
        var jana = Guid.Parse("11111111-0000-4000-8000-000000000001");
        var tom = Guid.Parse("11111111-0000-4000-8000-000000000002");
        await AppendAsync(database, TenantA, Entry(at: Start, actor: jana, kind: "create"));
        await AppendAsync(database, TenantA, Entry(at: Start.AddMinutes(1), actor: tom, kind: "update"));
        await AppendAsync(database, TenantA, Entry(at: Start.AddMinutes(2), actor: tom, kind: "delete"));
        await AppendAsync(database, TenantB, Entry(at: Start.AddMinutes(1), actor: tom, kind: "update"));

        async Task<AuditPage> List(Guid tenant, AuditFilter filter)
        {
            using var scope = AmbientTenantContext.Use(tenant);
            await using var db = Context(database);
            return await new EfAuditLogReader(db).ListAsync(new AuditListQuery(50, true, filter, null, true), CancellationToken.None);
        }

        Assert.Equal(2, (await List(TenantA, new AuditFilter { ActorIds = [tom] })).Total);
        Assert.Equal(3, (await List(TenantA, new AuditFilter { ActorIds = [tom, jana] })).Total);
        Assert.Equal(2, (await List(TenantA, new AuditFilter { Kinds = ["update", "delete"] })).Total);
        Assert.Equal(1, (await List(TenantA, new AuditFilter { OccurredAtGte = Start.AddMinutes(1), OccurredAtLt = Start.AddMinutes(2) })).Total);
        Assert.Equal(1, (await List(TenantB, new AuditFilter())).Total);
        Assert.Equal(0, (await List(TenantB, new AuditFilter { Kinds = ["create"] })).Total);
    }
}

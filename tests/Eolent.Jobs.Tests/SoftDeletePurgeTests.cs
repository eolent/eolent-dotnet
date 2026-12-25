using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Jobs.Application;
using Eolent.Jobs.Infrastructure;
using Eolent.Kernel.Data;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Jobs.Tests;

/// <summary>The purge of expired soft-deleted records (spec/soft-delete.md section 5).</summary>
public sealed class SoftDeletePurgeTests
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    private sealed class Note : ITenantScoped, ISoftDeletable
    {
        public Guid Id { get; init; } = Guid.CreateVersion7();

        public Guid TenantId { get; set; }

        public string Text { get; set; } = string.Empty;

        public bool IsDeleted { get; set; }

        public DateTimeOffset? DeletedAt { get; set; }

        public Guid? DeletedBy { get; set; }
    }

    private sealed class NoteContext(DbContextOptions<NoteContext> options, ITenantContext tenant) : EolentDbContext(options, tenant)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Note>();
        }
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Days(int days) : ISoftDeleteRetention
    {
        public Task<int> GetDaysAsync(CancellationToken cancellationToken) => Task.FromResult(days);
    }

    private sealed class Tenants : IActiveTenantList
    {
        public Task<IReadOnlyList<Guid>> ListActiveAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>([TenantA, TenantB]);
    }

    private sealed class RefuseStuck : IDeletionHandler
    {
        public Task DeletingAsync(IReadOnlyList<object> deleted, CancellationToken cancellationToken)
            => deleted.OfType<Note>().Any(static n => n.Text == "stuck") ? throw new InvalidOperationException("stuck") : Task.CompletedTask;
    }

    private sealed class Rig : IDisposable
    {
        private readonly ServiceProvider _provider;

        public Rig(int retentionDays)
        {
            var database = Guid.NewGuid().ToString();
            var services = new ServiceCollection();
            services.AddLogging();
            Time = new ManualTime(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            services.AddSingleton<TimeProvider>(Time);
            services.AddEolent(static _ => { });
            services.AddEolentTenancy();
            services.AddEolentData<NoteContext>((_, options) => options.UseInMemoryDatabase(database));
            services.AddSingleton<ISoftDeleteRetention>(new Days(retentionDays));
            services.AddSingleton<IActiveTenantList, Tenants>();
            services.AddScoped<IDeletionHandler, RefuseStuck>();
            services.AddScoped<ISoftDeletePurger, EfSoftDeletePurger>();
            _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        }

        public ManualTime Time { get; }

        public async Task<Guid> AddAsync(Guid tenant, string text)
        {
            using var _ = AmbientTenantContext.Use(tenant);
            await using var scope = _provider.CreateAsyncScope();
            var note = new Note { Text = text };
            scope.ServiceProvider.GetRequiredService<NoteContext>().Add(note);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            return note.Id;
        }

        public async Task AddAndDeleteManyAsync(Guid tenant, int count)
        {
            using var _ = AmbientTenantContext.Use(tenant);
            await using var scope = _provider.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<NoteContext>();
            var notes = Enumerable.Range(0, count).Select(static i => new Note { Text = "n" + i }).ToList();
            context.AddRange(notes);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            context.RemoveRange(notes);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        public async Task DeleteAsync(Guid tenant, Guid id)
        {
            using var _ = AmbientTenantContext.Use(tenant);
            await using var scope = _provider.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<NoteContext>();
            context.Remove(await context.Set<Note>().SingleAsync(n => n.Id == id));
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        public async Task<int> PurgeAsync()
        {
            await using var scope = _provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ISoftDeletePurger>().PurgeExpiredAsync(CancellationToken.None);
        }

        public async Task<List<string>> AllAsync(Guid tenant)
        {
            using var _ = AmbientTenantContext.Use(tenant);
            await using var scope = _provider.CreateAsyncScope();
            return [.. (await scope.ServiceProvider.GetRequiredService<NoteContext>().IncludingDeleted<Note>().ToListAsync()).Select(static n => n.Text).Order(StringComparer.Ordinal)];
        }

        public void Dispose() => _provider.Dispose();
    }

    [Fact]
    public async Task Only_records_deleted_longer_ago_than_the_period_are_removed_in_every_tenant()
    {
        using var rig = new Rig(30);
        var oldA = await rig.AddAsync(TenantA, "old-a");
        var oldB = await rig.AddAsync(TenantB, "old-b");
        var freshA = await rig.AddAsync(TenantA, "fresh-a");
        var liveA = await rig.AddAsync(TenantA, "live-a");
        await rig.DeleteAsync(TenantA, oldA);
        await rig.DeleteAsync(TenantB, oldB);
        rig.Time.Now = rig.Time.Now.AddDays(25);
        await rig.DeleteAsync(TenantA, freshA);
        rig.Time.Now = rig.Time.Now.AddDays(10);

        var removed = await rig.PurgeAsync();

        Assert.Equal(2, removed);
        Assert.Equal(["fresh-a", "live-a"], await rig.AllAsync(TenantA));
        Assert.Empty(await rig.AllAsync(TenantB));
        Assert.NotEqual(Guid.Empty, liveA);
    }

    [Fact]
    public async Task Many_records_are_all_removed()
    {
        using var rig = new Rig(30);
        var ids = new List<Guid>();
        for (var i = 0; i < 12; i++)
        {
            ids.Add(await rig.AddAsync(TenantA, "n" + i));
        }

        foreach (var id in ids)
        {
            await rig.DeleteAsync(TenantA, id);
        }

        rig.Time.Now = rig.Time.Now.AddDays(31);

        Assert.Equal(12, await rig.PurgeAsync());
        Assert.Empty(await rig.AllAsync(TenantA));
        Assert.Equal(0, await rig.PurgeAsync());
    }

    [Fact]
    public async Task With_a_period_of_zero_a_delete_is_a_purge_at_once_and_nothing_is_left_to_restore()
    {
        using var rig = new Rig(0);
        var id = await rig.AddAsync(TenantA, "gone");

        await rig.DeleteAsync(TenantA, id);

        Assert.Empty(await rig.AllAsync(TenantA));
    }

    [Fact]
    public async Task More_than_one_batch_is_removed_in_one_run()
    {
        using var rig = new Rig(30);
        await rig.AddAndDeleteManyAsync(TenantA, 1203);
        rig.Time.Now = rig.Time.Now.AddDays(31);

        Assert.Equal(1203, await rig.PurgeAsync());
        Assert.Empty(await rig.AllAsync(TenantA));
    }

    [Fact]
    public async Task One_record_that_cannot_be_purged_does_not_block_the_others_and_fails_the_run()
    {
        using var rig = new Rig(30);
        var first = await rig.AddAsync(TenantA, "a");
        var stuck = await rig.AddAsync(TenantA, "stuck");
        var last = await rig.AddAsync(TenantA, "z");
        await rig.DeleteAsync(TenantA, stuck);
        await rig.DeleteAsync(TenantA, first);
        await rig.DeleteAsync(TenantA, last);
        rig.Time.Now = rig.Time.Now.AddDays(31);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(rig.PurgeAsync);

        Assert.Contains("1 soft-deleted", failure.Message, StringComparison.Ordinal);
        Assert.Equal(["stuck"], await rig.AllAsync(TenantA));
    }
}

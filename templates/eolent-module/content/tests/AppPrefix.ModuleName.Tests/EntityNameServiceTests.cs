using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;
using AppPrefix.ModuleName.Application;
using AppPrefix.ModuleName.Contracts;
using AppPrefix.ModuleName.Domain;

namespace AppPrefix.ModuleName.Tests;

/// <summary>The use cases, with the store replaced by a list in memory: the rules of the module are tested without a database.</summary>
public sealed class EntityNameServiceTests
{
    private sealed class MemoryStore : IEntityNameStore
    {
        public List<EntityName> Rows { get; } = [];

        public Task<EntityName?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(r => r.Id == id));

        public Task<IReadOnlyList<EntityName>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<EntityName>>([.. Rows.Where(r => ids.Contains(r.Id))]);

        public Task<IReadOnlyList<EntityName>> SearchAsync(string text, int limit, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<EntityName>>([.. Rows.Where(r => r.Name.Contains(text, StringComparison.Ordinal)).Take(limit)]);

        public Task<EntityNamePage> ListAsync(int limit, EntityNamePosition? after, IReadOnlyCollection<Guid>? ids, CancellationToken cancellationToken)
            => Task.FromResult(new EntityNamePage([.. Rows.OrderByDescending(static r => r.CreatedAt).Take(limit)], Rows.Count > limit));

        public Task<int> CountAsync(IReadOnlyCollection<Guid>? ids, CancellationToken cancellationToken) => Task.FromResult(Rows.Count);

        public void Add(EntityName entity) => Rows.Add(entity);
    }

    private sealed class CountingUnit : IUnitOfWork
    {
        public int Commits { get; private set; }

        public Task CommitAsync(CancellationToken cancellationToken)
        {
            Commits++;
            return Task.CompletedTask;
        }
    }

    private sealed class Ids : IIdGenerator
    {
        public Guid NewId() => Guid.CreateVersion7();
    }

    private static (EntityNameService Service, MemoryStore Store, CountingUnit Unit) Create()
    {
        var store = new MemoryStore();
        var unit = new CountingUnit();
        return (new EntityNameService(store, unit, new Ids(), TimeProvider.System), store, unit);
    }

    [Fact]
    public async Task A_new_entity_is_stored_and_committed_once()
    {
        var (service, store, unit) = Create();
        var created = await service.CreateAsync(new CreateEntityName("First"), CancellationToken.None);
        Assert.Equal("First", Assert.Single(store.Rows).Name);
        Assert.Equal(created.Id, store.Rows[0].Id);
        Assert.Equal(1, unit.Commits);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_name_that_is_empty_is_refused_and_nothing_is_stored(string name)
    {
        var (service, store, unit) = Create();
        await Assert.ThrowsAsync<EolentValidationException>(() => service.CreateAsync(new CreateEntityName(name), CancellationToken.None));
        Assert.Empty(store.Rows);
        Assert.Equal(0, unit.Commits);
    }

    [Fact]
    public async Task A_name_that_is_too_long_is_refused()
    {
        var (service, _, _) = Create();
        await Assert.ThrowsAsync<EolentValidationException>(() => service.CreateAsync(new CreateEntityName(new string('x', CreateEntityNameValidator.NameLength + 1)), CancellationToken.None));
    }

    [Fact]
    public async Task A_change_without_a_name_leaves_the_entity_alone()
    {
        var (service, _, unit) = Create();
        var created = await service.CreateAsync(new CreateEntityName("First"), CancellationToken.None);
        await service.UpdateAsync(created, new UpdateEntityName(), CancellationToken.None);
        Assert.Equal("First", created.Name);
        Assert.Equal(2, unit.Commits);
    }

    [Fact]
    public async Task A_change_with_a_name_renames_the_entity()
    {
        var (service, _, _) = Create();
        var created = await service.CreateAsync(new CreateEntityName("First"), CancellationToken.None);
        await service.UpdateAsync(created, new UpdateEntityName { Name = "Second" }, CancellationToken.None);
        Assert.Equal("Second", created.Name);
    }

    [Fact]
    public async Task An_entity_that_does_not_exist_is_not_found()
    {
        var (service, _, _) = Create();
        await Assert.ThrowsAsync<EolentException>(() => service.GetRequiredAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task The_lookup_for_other_modules_finds_by_id_by_many_ids_and_by_text()
    {
        var (service, _, _) = Create();
        var first = await service.CreateAsync(new CreateEntityName("Alpha"), CancellationToken.None);
        var second = await service.CreateAsync(new CreateEntityName("Beta"), CancellationToken.None);
        Assert.Equal("Alpha", (await service.GetAsync(first.Id, CancellationToken.None))?.Name);
        Assert.Null(await service.GetAsync(Guid.NewGuid(), CancellationToken.None));
        Assert.Equal(2, (await service.GetManyAsync([first.Id, second.Id, Guid.NewGuid()], CancellationToken.None)).Count);
        Assert.Equal("Beta", Assert.Single(await service.SearchAsync("et", 10, CancellationToken.None)).Name);
    }

    [Fact]
    public async Task The_total_counts_every_entity_of_the_tenant()
    {
        var (service, _, _) = Create();
        await service.CreateAsync(new CreateEntityName("A"), CancellationToken.None);
        await service.CreateAsync(new CreateEntityName("B"), CancellationToken.None);
        Assert.Equal(2, await service.CountAsync(null, CancellationToken.None));
    }

    [Fact]
    public async Task The_lookup_refuses_an_unbounded_request()
    {
        var (service, _, _) = Create();
        var tooMany = Enumerable.Range(0, IEntityNameLookup.MaxItems + 1).Select(static _ => Guid.NewGuid()).ToList();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.GetManyAsync(tooMany, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.SearchAsync("a", IEntityNameLookup.MaxItems + 1, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.SearchAsync("a", 0, CancellationToken.None));
    }
}

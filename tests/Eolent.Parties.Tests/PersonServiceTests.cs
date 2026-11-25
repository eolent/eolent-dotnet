using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Parties.Application;
using Eolent.Parties.Domain;

namespace Eolent.Parties.Tests;

/// <summary>The use cases of people, with the store replaced by a list in memory. Each test names the PRD requirement it proves.</summary>
public sealed class PersonServiceTests
{
    internal sealed class MemoryPeople : IPersonStore
    {
        public List<Person> Rows { get; } = [];

        public List<PersonDistinctPair> Pairs { get; } = [];

        public Task<Person?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(r => r.Id == id));

        public Task<IReadOnlyList<Person>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Person>>([.. Rows.Where(r => ids.Contains(r.Id))]);

        public Task<IReadOnlyList<Person>> SearchAsync(string text, int limit, bool includeDeactivated, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Person>>([.. Rows.Where(r => !r.IsErased && (includeDeactivated || r.IsActive) && r.NameKey.Contains(PartyText.Plain(text), StringComparison.Ordinal)).Take(limit)]);

        public Task<Guid?> FindByEmailAsync(string email, Guid? except, CancellationToken cancellationToken)
            => Task.FromResult(Rows.FirstOrDefault(r => r.Email == email && r.Id != except)?.Id);

        public Task<IReadOnlyList<Person>> FindNamesakesAsync(string nameKey, Guid? except, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Person>>([.. Rows.Where(r => r.NameKey == nameKey && !r.IsErased && r.Id != except)]);

        public Task<IReadOnlyList<Guid>> GetDistinctIdsAsync(Guid personId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Guid>>([.. Pairs.Where(p => p.PersonAId == personId).Select(static p => p.PersonBId)]);

        public Task<PersonPage> ListAsync(int limit, PersonPosition? after, bool includeDeactivated, CancellationToken cancellationToken)
            => Task.FromResult(new PersonPage([.. Rows.Where(r => includeDeactivated || r.IsActive).Take(limit)], Rows.Count > limit));

        public Task<int> CountAsync(bool includeDeactivated, CancellationToken cancellationToken) => Task.FromResult(Rows.Count);

        public Func<Guid, Guid?>? Linked { get; set; }

        public Task<Guid?> FindLinkedCompanyAsync(Guid personId, CancellationToken cancellationToken) => Task.FromResult(Linked?.Invoke(personId));

        public void Add(Person person) => Rows.Add(person);

        public void AddPair(PersonDistinctPair pair) => Pairs.Add(pair);
    }

    private sealed class Confirmer(Guid? user) : IDistinctConfirmer
    {
        public Task<Guid?> ConfirmerAsync(CancellationToken cancellationToken) => Task.FromResult(user);
    }

    private sealed class Unit : IUnitOfWork
    {
        public Task CommitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Ids : IIdGenerator
    {
        public Guid NewId() => Guid.CreateVersion7();
    }

    private sealed class Outbox : IOutbox
    {
        public List<string> Types { get; } = [];

        public IReadOnlyList<EventEnvelope> Pending => [];

        public void Add(EventEnvelope envelope)
        {
        }

        public EventEnvelope Publish<TData>(string type, TData data, string? subject = null)
            where TData : notnull
        {
            Types.Add(type);
            return null!;
        }

        public void Clear() => Types.Clear();
    }

    private static readonly Guid Admin = Guid.Parse("cccccccc-0000-4000-8000-000000000003");

    private static (PersonService Service, MemoryPeople Store, Outbox Outbox) Create(bool mayConfirm = true)
    {
        var store = new MemoryPeople();
        var outbox = new Outbox();
        return (new PersonService(store, new Unit(), new Ids(), TimeProvider.System, outbox, new Confirmer(mayConfirm ? Admin : null)), store, outbox);
    }

    private static MergePatch Patch(string json) => MergePatch.Read(JsonDocument.Parse(json).RootElement, PersonDraft.PatchNames, PersonDraft.PatchBooleans);

    private static async Task<EolentValidationException> RefusedAsync(Func<Task> action) => await Assert.ThrowsAsync<EolentValidationException>(action);

    [Fact]
    [Trait("requirement", "P1")]
    public async Task A_person_with_a_first_and_a_last_name_is_stored_with_a_name_key_and_announced()
    {
        var (service, store, outbox) = Create();
        var person = await service.CreateAsync(new CreatePerson(" Jan ", "Nowák", Email: " Jan@Example.COM "), CancellationToken.None);
        Assert.Equal("Jan", person.FirstName);
        Assert.Equal("jan@example.com", person.Email);
        Assert.Equal("jan nowak", person.NameKey);
        Assert.Single(store.Rows);
        Assert.Equal(["parties.person.created"], outbox.Types);
    }

    [Theory]
    [Trait("requirement", "P1")]
    [InlineData("", "Nowak")]
    [InlineData("Jan", " ")]
    public async Task A_person_without_both_names_is_refused(string first, string last)
    {
        var (service, store, _) = Create();
        await RefusedAsync(() => service.CreateAsync(new CreatePerson(first, last), CancellationToken.None));
        Assert.Empty(store.Rows);
    }

    [Fact]
    [Trait("requirement", "P3")]
    public void The_name_key_ignores_case_accents_spaces_and_the_order_of_the_names()
    {
        Assert.Equal(PartyText.NameKey("Jan", "Nowak"), PartyText.NameKey("  NOWAK ", "jan"));
        Assert.Equal(PartyText.NameKey("Jan", "Nowak"), PartyText.NameKey("Ján", "Nowák"));
        Assert.NotEqual(PartyText.NameKey("Jan", "Nowak"), PartyText.NameKey("Jana", "Nowak"));
    }

    [Fact]
    [Trait("requirement", "P3")]
    public async Task A_second_person_with_the_same_e_mail_is_refused_with_the_id_of_the_first()
    {
        var (service, _, _) = Create();
        var first = await service.CreateAsync(new CreatePerson("Jan", "Nowak", Email: "jan@example.com"), CancellationToken.None);
        var refused = await RefusedAsync(() => service.CreateAsync(new CreatePerson("Petr", "Svoboda", Email: "JAN@example.com"), CancellationToken.None));
        var item = Assert.Single(refused.Items);
        Assert.Equal("Parties.Person.EmailExists", item.Code);
        Assert.Equal(first.Id, item.Arguments!["existingId"]);
    }

    [Fact]
    [Trait("requirement", "P3")]
    public async Task A_namesake_is_refused_unless_a_user_with_the_permission_confirms_a_different_human()
    {
        var (service, store, _) = Create();
        var first = await service.CreateAsync(new CreatePerson("Jan", "Nowak"), CancellationToken.None);
        var refused = await RefusedAsync(() => service.CreateAsync(new CreatePerson("NOWAK", "ján"), CancellationToken.None));
        Assert.Equal("Parties.Person.NameExists", Assert.Single(refused.Items).Code);
        Assert.Equal(first.Id, refused.Items[0].Arguments!["existingId"]);
        Assert.Single(store.Rows);

        var second = await service.CreateAsync(new CreatePerson("Jan", "Nowak", ConfirmDistinct: true), CancellationToken.None);
        Assert.Equal(2, store.Rows.Count);
        Assert.Equal(2, store.Pairs.Count);
        Assert.Contains(store.Pairs, p => p.PersonAId == first.Id && p.PersonBId == second.Id && p.ConfirmedBy == Admin);
        Assert.Contains(store.Pairs, p => p.PersonAId == second.Id && p.PersonBId == first.Id);
    }

    [Fact]
    [Trait("requirement", "P3")]
    public async Task Without_the_permission_the_confirmation_is_forbidden_and_nothing_is_stored()
    {
        var (service, store, _) = Create(mayConfirm: false);
        await service.CreateAsync(new CreatePerson("Jan", "Nowak"), CancellationToken.None);
        await Assert.ThrowsAsync<EolentException>(() => service.CreateAsync(new CreatePerson("Jan", "Nowak", ConfirmDistinct: true), CancellationToken.None));
        Assert.Single(store.Rows);
        Assert.Empty(store.Pairs);
    }

    [Fact]
    [Trait("requirement", "P3")]
    public async Task Erased_people_are_left_out_of_the_name_check_and_a_pair_that_exists_is_not_asked_again()
    {
        var (service, store, _) = Create();
        var first = await service.CreateAsync(new CreatePerson("Jan", "Nowak"), CancellationToken.None);
        first.ErasedAt = DateTimeOffset.UtcNow;
        first.NameKey = "erased-placeholder";
        var second = await service.CreateAsync(new CreatePerson("Jan", "Nowak"), CancellationToken.None);
        var third = await service.CreateAsync(new CreatePerson("Jan", "Nowak", ConfirmDistinct: true), CancellationToken.None);

        // Renaming the third and renaming it back meets the second again: the pair is known, so no confirmation is needed.
        await service.UpdateAsync(third, Patch("""{ "firstName": "Honza" }"""), CancellationToken.None);
        await service.UpdateAsync(third, Patch("""{ "firstName": "Jan" }"""), CancellationToken.None);
        Assert.Equal(["Jan", "Jan"], store.Rows.Where(r => r.Id != first.Id).Select(static r => r.FirstName));
        Assert.Equal(2, store.Pairs.Count);
        Assert.NotEqual(second.Id, third.Id);
    }

    [Fact]
    [Trait("requirement", "P3")]
    public async Task A_change_into_a_namesake_or_into_a_used_e_mail_is_refused()
    {
        var (service, _, _) = Create();
        await service.CreateAsync(new CreatePerson("Jan", "Nowak", Email: "jan@example.com"), CancellationToken.None);
        var other = await service.CreateAsync(new CreatePerson("Petr", "Svoboda"), CancellationToken.None);
        await RefusedAsync(() => service.UpdateAsync(other, Patch("""{ "email": "jan@example.com" }"""), CancellationToken.None));
        await RefusedAsync(() => service.UpdateAsync(other, Patch("""{ "firstName": "Jan", "lastName": "Nowak" }"""), CancellationToken.None));
        Assert.Equal("Petr", other.FirstName);
    }

    [Fact]
    [Trait("requirement", "P1")]
    public async Task A_patch_changes_what_it_names_and_a_null_clears_an_optional_value()
    {
        var (service, _, outbox) = Create();
        var person = await service.CreateAsync(new CreatePerson("Jan", "Nowak", Phone: "123"), CancellationToken.None);
        await service.UpdateAsync(person, Patch("""{ "title": "Ing.", "phone": null }"""), CancellationToken.None);
        Assert.Equal("Ing.", person.Title);
        Assert.Null(person.Phone);
        Assert.Equal("jan nowak", person.NameKey);
        Assert.Contains("parties.person.updated", outbox.Types);
        await RefusedAsync(() => service.UpdateAsync(person, Patch("""{ "lastName": null }"""), CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "D1")]
    public async Task A_person_is_deactivated_and_reactivated_and_an_erased_person_cannot_come_back()
    {
        var (service, _, outbox) = Create();
        var person = await service.CreateAsync(new CreatePerson("Jan", "Nowak"), CancellationToken.None);
        await service.DeactivateAsync(person, CancellationToken.None);
        Assert.False(person.IsActive);
        Assert.Equal(PartyStatuses.Deactivated, (await service.GetAsync(person.Id, CancellationToken.None))!.Status);
        await service.ReactivateAsync(person, CancellationToken.None);
        Assert.True(person.IsActive);
        Assert.Equal(["parties.person.created", "parties.person.deactivated", "parties.person.reactivated"], outbox.Types);
        person.ErasedAt = DateTimeOffset.UtcNow;
        person.Status = PartyStatuses.Deactivated;
        await RefusedAsync(() => service.ReactivateAsync(person, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "K1")]
    public async Task The_lookup_finds_people_by_id_many_ids_and_name_and_never_shows_the_legacy_id()
    {
        var (service, _, _) = Create();
        var jan = await service.CreateAsync(new CreatePerson("Jan", "Nowak"), CancellationToken.None);
        jan.LegacyId = "erp:7";
        var petr = await service.CreateAsync(new CreatePerson("Petr", "Svoboda"), CancellationToken.None);
        await service.DeactivateAsync(petr, CancellationToken.None);
        var info = await service.GetAsync(jan.Id, CancellationToken.None);
        Assert.Equal("Nowak", info!.LastName);
        Assert.DoesNotContain("erp:7", JsonSerializer.Serialize(info), StringComparison.Ordinal);
        Assert.Equal(2, (await service.GetManyAsync([jan.Id, petr.Id], CancellationToken.None)).Count);
        Assert.Equal(["Nowak"], (await service.SearchAsync("nowák", 10, false, CancellationToken.None)).Select(static p => p.LastName));
        Assert.Empty(await service.SearchAsync("svoboda", 10, false, CancellationToken.None));
        Assert.Single(await service.SearchAsync("svoboda", 10, true, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.SearchAsync("x", 201, false, CancellationToken.None));
    }
}

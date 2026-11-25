using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Validation;
using Eolent.Parties.Domain;

namespace Eolent.Parties.Application;

/// <summary>The use cases of relationship names (R1, R2): a per-tenant list that starts with owner, director, employee, contact and accountant.</summary>
public sealed class RelationshipNameService
{
    private readonly IRelationshipNameStore _store;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;

    /// <summary>Creates the service.</summary>
    public RelationshipNameService(IRelationshipNameStore store, IUnitOfWork unit, IIdGenerator ids, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        _store = store;
        _unit = unit;
        _ids = ids;
        _time = time;
    }

    /// <summary>
    /// Adds the starting set (R2) to a tenant that has no relationship name yet and answers the names. Names are never deleted, so an empty list means the set was never added. The platform has no hook that runs when a
    /// module is installed for a tenant (an open question of the build), so provisioning calls this (the operation <c>starting-set</c>), and a write that needs a name calls it too. A read never writes.
    /// </summary>
    public async Task<IReadOnlyList<RelationshipName>> SeedAsync(CancellationToken cancellationToken)
    {
        await EnsureStartingSetAsync(cancellationToken).ConfigureAwait(false);
        return await _store.ListAsync(false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds the starting set (R2) to a tenant that has no relationship name yet; used by the writes that need a name. Two first writes of a tenant at the same moment can both try: the second is refused by the unique code
    /// and answers an error the client may repeat.
    /// </summary>
    public async Task EnsureStartingSetAsync(CancellationToken cancellationToken)
    {
        if (await _store.CountAsync(cancellationToken).ConfigureAwait(false) > 0)
        {
            return;
        }

        var now = _time.GetUtcNow();
        foreach (var (code, english) in StartingRelationshipNames.All)
        {
            var name = new RelationshipName { Id = _ids.NewId(), Code = code, CreatedAt = now, UpdatedAt = now };
            _store.Add(name);
            Attach(name, "en", english);
        }

        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The relationship names, by code.</summary>
    public Task<IReadOnlyList<RelationshipName>> ListAsync(bool includeDeactivated, CancellationToken cancellationToken) => _store.ListAsync(includeDeactivated, cancellationToken);

    /// <summary>One relationship name; <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<RelationshipName> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await _store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>Adds a relationship name.</summary>
    public Task<RelationshipName> CreateAsync(CreateRelationshipName request, CancellationToken cancellationToken)
        => InSerializableAsync(token => CreateCoreAsync(request, token), cancellationToken);

    /// <summary>Runs <paramref name="work"/> (its reads, checks and commit) in a serialisable transaction: the rules over rows hold when requests race (PRD X3), and a unique index that still refuses is answered like its check (PRD X4).</summary>
    public Task<T> InSerializableAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
        => PartiesTransactions.RunAsync(_unit, work, cancellationToken);

    private async Task<RelationshipName> CreateCoreAsync(CreateRelationshipName request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        new CreateRelationshipNameValidator().Validate(request).ThrowIfInvalid();
        await EnsureStartingSetAsync(cancellationToken).ConfigureAwait(false);
        var code = request.Code!.Trim();
        if (await _store.FindByCodeAsync(code, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            throw new EolentValidationException([new ValidationItem("Parties.RelationshipName.CodeExists", "code", null, new Dictionary<string, object?> { ["existingId"] = existing })]);
        }

        var now = _time.GetUtcNow();
        var name = new RelationshipName { Id = _ids.NewId(), Code = code, CreatedAt = now, UpdatedAt = now };
        _store.Add(name);
        foreach (var (language, text) in request.Texts!)
        {
            Attach(name, Language(language), text.Trim());
        }

        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return name;
    }

    /// <summary>
    /// Renames a relationship name: each language in <paramref name="texts"/> is set, and a language with a null text is removed. The name keeps at least one display name. The code does not change.
    /// </summary>
    public async Task RenameAsync(RelationshipName name, IReadOnlyDictionary<string, string?> texts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(texts);
        var after = name.Texts.ToDictionary(static t => t.Language, static t => t, StringComparer.Ordinal);
        foreach (var (given, text) in texts)
        {
            if (string.IsNullOrWhiteSpace(given) || given.Length > 10 || (text is not null && (string.IsNullOrWhiteSpace(text) || text.Length > 100)))
            {
                throw new EolentValidationException([ValidationItem.Invalid("texts")]);
            }

            var language = Language(given);

            if (text is null)
            {
                if (after.Remove(language, out var gone))
                {
                    name.Texts.Remove(gone);
                    _store.RemoveText(gone);
                }
            }
            else if (after.TryGetValue(language, out var current))
            {
                current.Text = text.Trim();
            }
            else
            {
                after[language] = Attach(name, language, text.Trim());
            }
        }

        if (after.Count == 0)
        {
            throw new EolentValidationException([ValidationItem.Required("texts")]);
        }

        name.UpdatedAt = _time.GetUtcNow();
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deactivates a relationship name: it is no longer offered for new memberships and stays on the existing ones (R1).</summary>
    public async Task DeactivateAsync(RelationshipName name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!name.IsActive)
        {
            return;
        }

        name.IsActive = false;
        name.UpdatedAt = _time.GetUtcNow();
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reactivates a relationship name.</summary>
    public async Task ReactivateAsync(RelationshipName name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.IsActive)
        {
            return;
        }

        name.IsActive = true;
        name.UpdatedAt = _time.GetUtcNow();
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // A language tag is kept in lower case: a database that compares text without regard to case would see "en" and "EN" as one key, and the tag is the same language either way.
    private static string Language(string tag) => tag.Trim().ToLowerInvariant();

    private RelationshipNameText Attach(RelationshipName name, string language, string text)
    {
        var item = new RelationshipNameText { RelationshipNameId = name.Id, Language = language, Text = text };
        name.Texts.Add(item);
        _store.AddText(item);
        return item;
    }
}

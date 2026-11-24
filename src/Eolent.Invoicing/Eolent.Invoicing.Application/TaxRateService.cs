using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Validation;

namespace Eolent.Invoicing.Application;

/// <summary>The use cases of tax rates (PRD T1).</summary>
public sealed class TaxRateService
{
    private readonly ITaxRateStore _store;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;

    /// <summary>Creates the service.</summary>
    public TaxRateService(ITaxRateStore store, IUnitOfWork unit, IIdGenerator ids, TimeProvider time)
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

    /// <summary>Creates a tax rate.</summary>
    public async Task<TaxRate> CreateAsync(CreateTaxRate request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var draft = TaxRateDraft.From(request);
        new TaxRateDraftValidator().Validate(draft).ThrowIfInvalid();
        var now = _time.GetUtcNow();
        var rate = new TaxRate { Id = _ids.NewId(), CreatedAt = now, UpdatedAt = now };
        draft.ApplyTo(rate);
        await RefuseNameAsync(rate, cancellationToken).ConfigureAwait(false);
        _store.Add(rate);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return rate;
    }

    /// <summary>One tax rate; <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<TaxRate> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await _store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>The tax rates by name.</summary>
    public Task<IReadOnlyList<TaxRate>> ListAsync(bool includeDeactivated, CancellationToken cancellationToken) => _store.ListAsync(includeDeactivated, cancellationToken);

    /// <summary>Changes a tax rate with a JSON Merge Patch. A line keeps the percent it was written with, so an old invoice does not change.</summary>
    public async Task UpdateAsync(TaxRate rate, Patch patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rate);
        ArgumentNullException.ThrowIfNull(patch);
        patch.ThrowIfInvalid();
        var draft = TaxRateDraft.From(rate, patch);
        new TaxRateDraftValidator().Validate(draft).ThrowIfInvalid();
        var candidate = new TaxRate { Id = rate.Id };
        draft.ApplyTo(candidate);
        if (candidate.Name != rate.Name)
        {
            await RefuseNameAsync(candidate, cancellationToken).ConfigureAwait(false);
        }

        draft.ApplyTo(rate);
        rate.UpdatedAt = _time.GetUtcNow();
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deactivates a tax rate: no new line uses it.</summary>
    public async Task DeactivateAsync(TaxRate rate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rate);
        if (rate.IsActive)
        {
            rate.Status = MasterStatuses.Deactivated;
            rate.UpdatedAt = _time.GetUtcNow();
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Reactivates a tax rate.</summary>
    public async Task ReactivateAsync(TaxRate rate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rate);
        if (!rate.IsActive)
        {
            rate.Status = MasterStatuses.Active;
            rate.UpdatedAt = _time.GetUtcNow();
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RefuseNameAsync(TaxRate rate, CancellationToken cancellationToken)
    {
        if (await _store.FindByNameAsync(rate.Name, cancellationToken).ConfigureAwait(false) is { } existing && existing != rate.Id)
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.TaxRate.NameExists", "name", null, new Dictionary<string, object?> { ["existingId"] = existing })]);
        }
    }
}

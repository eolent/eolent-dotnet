using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Jobs.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Persistence;

namespace Eolent.Jobs.Application;

/// <summary>The body of a new holiday override.</summary>
public sealed record CreateHoliday
{
    /// <summary>The day, <c>YYYY-MM-DD</c>.</summary>
    public string? Date { get; init; }

    /// <summary>A calendar of the deployment, built in or registered.</summary>
    public string? Calendar { get; init; }

    /// <summary><c>add</c> or <c>remove</c>.</summary>
    public string? Kind { get; init; }
}

/// <summary>The use cases of holiday overrides (spec/jobs.md section 6). They are tenant-scoped data, isolated and audited by the data layer.</summary>
public sealed class HolidayService
{
    private readonly IHolidayStore _store;
    private readonly JobCatalog _catalog;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;

    /// <summary>Creates the service.</summary>
    public HolidayService(IHolidayStore store, JobCatalog catalog, IUnitOfWork unit, IIdGenerator ids, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        _store = store;
        _catalog = catalog;
        _unit = unit;
        _ids = ids;
        _time = time;
    }

    /// <summary>The overrides of the current tenant.</summary>
    public Task<IReadOnlyList<Holiday>> ListAsync(CancellationToken cancellationToken) => _store.ListAsync(cancellationToken);

    /// <summary>Creates an override; <c>400 Eolent.Validation</c> names each property that is missing or not valid.</summary>
    public async Task<Holiday> CreateAsync(CreateHoliday request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var problems = new List<ValidationItem>();
        DateOnly date = default;
        if (request.Date is null)
        {
            problems.Add(ValidationItem.Required("/date"));
        }
        else if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
        {
            problems.Add(ValidationItem.Invalid("/date"));
        }

        if (request.Calendar is null)
        {
            problems.Add(ValidationItem.Required("/calendar"));
        }
        else if (_catalog.Calendar(request.Calendar) is null)
        {
            problems.Add(new ValidationItem("Eolent.Validation.UnknownValue", "/calendar"));
        }

        HolidayKind kind = default;
        if (request.Kind is null)
        {
            problems.Add(ValidationItem.Required("/kind"));
        }
        else if (request.Kind is not ("add" or "remove"))
        {
            problems.Add(ValidationItem.Invalid("/kind"));
        }
        else
        {
            kind = request.Kind == "add" ? HolidayKind.Add : HolidayKind.Remove;
        }

        if (problems.Count > 0)
        {
            throw new EolentValidationException(problems);
        }

        var holiday = new Holiday { Id = _ids.NewId(), Date = date, Calendar = request.Calendar!, Kind = kind, CreatedAt = _time.GetUtcNow() };
        _store.Add(holiday);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return holiday;
    }

    /// <summary>Deletes an override of the current tenant; <c>404</c> when there is none (also for one of another tenant).</summary>
    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var holiday = await _store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        _store.Remove(holiday);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}

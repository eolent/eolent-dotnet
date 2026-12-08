using System;
using Eolent.Kernel.Tenants;

namespace Eolent.Jobs.Domain;

/// <summary>What a holiday override does to its day (spec/jobs.md section 6).</summary>
public enum HolidayKind
{
    /// <summary>The day is not a working day.</summary>
    Add,

    /// <summary>The day is a working day although the calendar says otherwise.</summary>
    Remove,
}

/// <summary>
/// A holiday override of a tenant (spec/jobs.md section 6): it changes one day of one calendar for the runs of <c>perTenant</c> and <c>boundTenant</c> jobs in its tenant. Host jobs use the calendars
/// without overrides. An override is created and deleted, never changed. When a tenant has both kinds for the same day of the same calendar, <see cref="HolidayKind.Add"/> wins.
/// </summary>
public sealed class Holiday : ITenantScoped
{
    /// <summary>The identifier, a UUIDv7 from <c>IIdGenerator</c>.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant the row belongs to; the data layer stamps it and never lets it change.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The day.</summary>
    public DateOnly Date { get; set; }

    /// <summary>The calendar it changes, built in or registered by the application.</summary>
    public string Calendar { get; set; } = string.Empty;

    /// <summary>Whether the day becomes a holiday or a working day.</summary>
    public HolidayKind Kind { get; set; }

    /// <summary>When the override was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }
}

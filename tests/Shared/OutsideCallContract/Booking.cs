using System;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Bookings.Domain;

/// <summary>Where a booking stands with the supplier.</summary>
public enum BookingState
{
    /// <summary>Not booked at the supplier.</summary>
    Open,

    /// <summary>Sent to the supplier and no answer stored: the supplier may or may not have it.</summary>
    InFlight,

    /// <summary>The supplier has it.</summary>
    Confirmed,

    /// <summary>The supplier said no.</summary>
    Refused,
}

/// <summary>Something that is booked at a supplier.</summary>
public sealed class Booking : ITenantScoped, IVersioned
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public string Version { get; set; } = string.Empty;

    public string Item { get; set; } = string.Empty;

    public string? Note { get; set; }

    public BookingState State { get; set; }

    /// <summary>Our reference, given to the supplier with the booking and kept for good: the supplier books one reference once.</summary>
    public string? Reference { get; set; }

    public string? SupplierNumber { get; set; }

    public DateTimeOffset? SentAt { get; set; }

    /// <summary>When the settle job last asked about it; until then, when it was sent. The job takes the longest unasked first.</summary>
    public DateTimeOffset? AskedAt { get; set; }

    /// <summary>Which sending this is, from 1: an answer counts only for the sending it was asked about.</summary>
    public int Sending { get; set; }

    /// <summary>When a person was told that nothing could be learned about it for too long.</summary>
    public DateTimeOffset? ReportedAt { get; set; }

    // docs: begin transitions
    public void Send(DateTimeOffset now)
    {
        State = BookingState.InFlight;
        Reference ??= "BK-" + Id.ToString("N");
        SentAt = now;
        AskedAt = now;
        Sending++;
        ReportedAt = null;
    }

    public void Confirm(string supplierNumber) => (State, SupplierNumber) = (BookingState.Confirmed, supplierNumber);

    public void Refuse() => State = BookingState.Refused;

    /// <summary>The supplier certainly does not have it, so it can be sent again, with the same reference.</summary>
    public void Reopen() => State = BookingState.Open;

    // docs: end transitions
}

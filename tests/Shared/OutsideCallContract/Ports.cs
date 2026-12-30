using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Bookings.Domain;

namespace Eolent.Bookings.Application;

/// <summary>The supplier, as the use case and the job see it. A call that fails throws <c>OutgoingCallException</c>.</summary>
public interface ISupplier
{
    /// <summary>Books the item under our reference and returns the supplier's number.</summary>
    Task<string> BookAsync(string reference, string item, CancellationToken cancellationToken);

    /// <summary>The supplier's number of the booking with our reference, or null when the supplier has none.</summary>
    Task<string?> FindAsync(string reference, CancellationToken cancellationToken);
}

public interface IBookingStore
{
    Task<Booking?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The bookings that have been in flight since before <paramref name="before"/>, the oldest first. For reading only.</summary>
    Task<IReadOnlyList<Booking>> InFlightSinceAsync(DateTimeOffset before, int limit, CancellationToken cancellationToken);
}

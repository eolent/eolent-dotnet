using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Bookings.Domain;

namespace Eolent.Bookings.Application;

/// <summary>The supplier answered with a success and a body that cannot be read. It carries no part of the body, which may hold personal data.</summary>
public sealed class UnreadableAnswerException() : Exception("The supplier's answer cannot be read.");

/// <summary>
/// The supplier, as the use case and the job see it. A call that fails throws <c>OutgoingCallException</c>, an answer that cannot be read
/// <see cref="UnreadableAnswerException"/>.
/// </summary>
public interface ISupplier
{
    /// <summary>Books the item under our reference and returns the supplier's number.</summary>
    Task<string> BookAsync(string reference, string item, CancellationToken cancellationToken);

    /// <summary>The supplier's number of the booking with our reference, or null when the supplier says that it has no such booking.</summary>
    Task<string?> FindAsync(string reference, CancellationToken cancellationToken);
}

public interface IBookingStore
{
    Task<Booking?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// The bookings sent before <paramref name="sentBefore"/>, still in flight and last asked about before <paramref name="askedBefore"/>:
    /// the longest unasked first, then by id, from the one after <paramref name="after"/>. For reading only.
    /// </summary>
    Task<IReadOnlyList<Booking>> InFlightAsync(DateTimeOffset sentBefore, DateTimeOffset askedBefore, Booking? after, int limit, CancellationToken cancellationToken);

    /// <summary>Notes that the supplier is being asked about a booking. Saved at once; it is not a change of the booking.</summary>
    Task MarkAskedAsync(Guid id, DateTimeOffset at, CancellationToken cancellationToken);
}

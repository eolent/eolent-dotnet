using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Bookings.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Outgoing;
using Eolent.Kernel.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Bookings.Application;

/// <summary>What is known about a booking at the supplier.</summary>
public enum SupplierOutcome
{
    Booked,
    Refused,

    /// <summary>The supplier certainly does not have it.</summary>
    NotBooked,

    /// <summary>The supplier may have it.</summary>
    Unknown,
}

public sealed record SupplierAnswer(SupplierOutcome Outcome, string? Number = null)
{
    // docs: begin failures
    /// <summary>What a failed call to book says. Only a failure that proves that nothing was booked may say so.</summary>
    public static SupplierAnswer Of(OutgoingCallException failure) => new(failure.Kind switch
    {
        // Nothing was sent.
        OutgoingCallFailureKind.NotConfigured or OutgoingCallFailureKind.CircuitOpen => SupplierOutcome.NotBooked,

        // The status the supplier documents for "no".
        OutgoingCallFailureKind.Refused when failure.StatusCode == HttpStatusCode.Conflict => SupplierOutcome.Refused,

        // The request itself was turned away (a bad credential, a bad request). 408 and 429 prove nothing for certain.
        OutgoingCallFailureKind.Refused when (int?)failure.StatusCode is >= 400 and < 500
            and not (408 or 429) => SupplierOutcome.NotBooked,

        // No answer, or a 5xx: a gateway or a crash after the work answers like this too.
        _ => SupplierOutcome.Unknown,
    });

    // docs: end failures
}

/// <summary>The second commit, shared by the use case and the job.</summary>
public static class BookingAnswers
{
    // docs: begin second-commit
    public static Task<Booking> RecordAsync(IConflictRetry retry, Guid id, int sending, SupplierAnswer answer, CancellationToken cancellationToken)
        => retry.RunAsync(
            async (services, token) =>
            {
                // Loaded again: the row of the first commit is stale, another writer may have changed it since.
                var booking = await services.GetRequiredService<IBookingStore>().FindAsync(id, token).ConfigureAwait(false)
                    ?? throw EolentException.NotFound();
                if (booking.State != BookingState.InFlight || booking.Sending != sending)
                {
                    return booking; // settled by someone else, or sent again since: this answer is not stored
                }

                var outbox = services.GetRequiredService<IOutbox>();
                switch (answer.Outcome)
                {
                    case SupplierOutcome.Booked:
                        booking.Confirm(answer.Number!);
                        outbox.Publish("bookings.booking.confirmed", new { bookingId = booking.Id, supplierNumber = booking.SupplierNumber });
                        break;
                    case SupplierOutcome.Refused:
                        booking.Refuse();
                        outbox.Publish("bookings.booking.refused", new { bookingId = booking.Id });
                        break;
                    case SupplierOutcome.NotBooked:
                        booking.Reopen();
                        break;
                    default:
                        return booking; // stays in flight
                }

                await services.GetRequiredService<IUnitOfWork>().CommitAsync(token).ConfigureAwait(false);
                return booking;
            },
            cancellationToken);

    // docs: end second-commit
}

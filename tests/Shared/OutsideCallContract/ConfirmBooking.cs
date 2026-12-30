using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Bookings.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Outgoing;
using Eolent.Kernel.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Bookings.Application;

/// <summary>Books a booking at the supplier: two commits with the call between them, and no transaction open during the call.</summary>
public sealed class ConfirmBooking(IConflictRetry retry, ISupplier supplier, TimeProvider time)
{
    /// <summary>
    /// Returns the booking as it now stands: <c>Confirmed</c>, <c>Refused</c>, or <c>InFlight</c> when nothing is known yet. Asked again, it
    /// calls the supplier only for a booking that is <c>Open</c>.
    /// </summary>
    public async Task<Booking> RunAsync(Guid id, CancellationToken cancellationToken)
    {
        // docs: begin first-commit
        var (booking, send) = await retry.RunAsync(
            async (services, token) =>
            {
                var booking = await services.GetRequiredService<IBookingStore>().FindAsync(id, token).ConfigureAwait(false)
                    ?? throw EolentException.NotFound();
                if (booking.State != BookingState.Open)
                {
                    return (booking, false); // the same request again, or a second user: no second call
                }

                booking.Send(time.GetUtcNow());

                // Of two requests at once one commits; the other loses the version race, runs again and finds the booking in flight.
                await services.GetRequiredService<IUnitOfWork>().CommitAsync(token).ConfigureAwait(false);
                return (booking, true);
            },
            cancellationToken).ConfigureAwait(false);
        if (!send)
        {
            return booking;
        }

        // docs: end first-commit
        // docs: begin call
        SupplierAnswer answer;
        OutgoingCallException? failed = null;
        try
        {
            var number = await supplier.BookAsync(booking.Reference!, booking.Item, cancellationToken).ConfigureAwait(false);
            answer = new SupplierAnswer(SupplierOutcome.Booked, number);
        }
        catch (OutgoingCallException failure)
        {
            (answer, failed) = (SupplierAnswer.Of(failure), failure);
        }
        catch (UnreadableAnswerException)
        {
            // It answered "yes" in a way nobody can read: it probably has the booking, and the job asks for the number.
            answer = new SupplierAnswer(SupplierOutcome.Unknown);
        }

        // Not the caller's token: a caller that has gone away must not lose the answer.
        booking = await BookingAnswers.RecordAsync(retry, id, booking.Sending, answer, CancellationToken.None).ConfigureAwait(false);
        return answer.Outcome == SupplierOutcome.NotBooked
            ? throw new EolentUnavailableException("The supplier cannot take the booking now.", failed!)
            : booking;

        // docs: end call
    }
}

using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Bookings.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Outgoing;
using Eolent.Kernel.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Bookings.Application;

/// <summary>
/// Settles the bookings left in flight (no answer, or the process stopped) by asking the supplier with our reference. It runs per tenant and
/// is safe to run again.
/// </summary>
public sealed class SettleBookingsJob(IBookingStore store, ISupplier supplier, IConflictRetry retry, TimeProvider time) : IJob
{
    /// <summary>Longer than the whole call of a request can take, so a booking that is still on its way is not judged.</summary>
    public static readonly TimeSpan SettleAfter = TimeSpan.FromMinutes(5);

    /// <summary>After this long with no answer to the question, a person is told.</summary>
    public static readonly TimeSpan ReportAfter = TimeSpan.FromDays(1);

    // docs: begin job
    public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        var unanswered = 0;
        foreach (var booking in await store.InFlightSinceAsync(time.GetUtcNow() - SettleAfter, 100, cancellationToken).ConfigureAwait(false))
        {
            string? number;
            try
            {
                number = await supplier.FindAsync(booking.Reference!, cancellationToken).ConfigureAwait(false);
            }
            catch (OutgoingCallException failure)
            {
                // The supplier cannot be asked: nothing is known, so nothing changes.
                unanswered++;
                await ReportAsync(booking, cancellationToken).ConfigureAwait(false);
                if (failure.Kind is OutgoingCallFailureKind.NotConfigured or OutgoingCallFailureKind.CircuitOpen)
                {
                    break; // the next call would fare no better
                }

                continue;
            }

            // "No booking with this reference", asked long after the call, means that it never arrived.
            var answer = number is null
                ? new SupplierAnswer(SupplierOutcome.NotBooked)
                : new SupplierAnswer(SupplierOutcome.Booked, number);
            await BookingAnswers.RecordAsync(retry, booking.Id, booking.Sending, answer, cancellationToken).ConfigureAwait(false);
        }

        if (unanswered > 0)
        {
            // The run fails, so the scheduler retries it and it shows among the failed runs.
            throw new EolentUnavailableException("The supplier could not be asked about every booking in flight.");
        }
    }

    // docs: end job
    private Task ReportAsync(Booking seen, CancellationToken cancellationToken)
        => seen.ReportedAt is not null || seen.SentAt > time.GetUtcNow() - ReportAfter
            ? Task.CompletedTask
            : retry.RunAsync(
                async (services, token) =>
                {
                    var booking = await services.GetRequiredService<IBookingStore>().FindAsync(seen.Id, token).ConfigureAwait(false);
                    if (booking is { State: BookingState.InFlight, ReportedAt: null })
                    {
                        booking.ReportedAt = time.GetUtcNow();
                        services.GetRequiredService<IOutbox>().Publish("bookings.booking.unsettled", new { bookingId = booking.Id, reference = booking.Reference });
                        await services.GetRequiredService<IUnitOfWork>().CommitAsync(token).ConfigureAwait(false);
                    }
                },
                cancellationToken);
}

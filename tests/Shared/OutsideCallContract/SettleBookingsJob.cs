using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Bookings.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Outgoing;
using Eolent.Kernel.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Bookings.Application;

/// <summary>
/// Settles the bookings left in flight (no answer, or the process stopped) by asking the supplier with our reference. It runs per tenant and
/// is safe to run again.
/// </summary>
public sealed partial class SettleBookingsJob(IBookingStore store, ISupplier supplier, IConflictRetry retry, TimeProvider time, ILogger<SettleBookingsJob> logger) : IJob
{
    /// <summary>Longer than the whole call of a request can take, so a booking that is still on its way is not judged.</summary>
    public static readonly TimeSpan SettleAfter = TimeSpan.FromMinutes(5);

    /// <summary>After this long with no answer to the question, a person is told.</summary>
    public static readonly TimeSpan ReportAfter = TimeSpan.FromDays(1);

    // docs: begin job
    private const int PageSize = 100;

    /// <summary>One run asks about this many at most; the next run goes on with those not asked for the longest.</summary>
    public const int MostPerRun = 1000;

    public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        var unanswered = 0;
        await foreach (var booking in ToAskAsync(time.GetUtcNow(), cancellationToken).ConfigureAwait(false))
        {
            string? number;
            try
            {
                number = await supplier.FindAsync(booking.Reference!, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is OutgoingCallException or UnreadableAnswerException)
            {
                // Nothing is known about this booking, so nothing changes. The others are still asked about.
                unanswered++;
                var call = failure as OutgoingCallException;
                LogUnanswered(logger, booking.Id, call?.Kind.ToString() ?? "unreadable answer", (int?)call?.StatusCode);
                await ReportAsync(booking, cancellationToken).ConfigureAwait(false);
                if (call?.Kind is OutgoingCallFailureKind.NotConfigured or OutgoingCallFailureKind.CircuitOpen)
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

    // Page after page, the longest unasked first. Each is marked before its question, so whatever comes of it, another is first next time.
    private async IAsyncEnumerable<Booking> ToAskAsync(DateTimeOffset started, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Booking? last = null;
        for (var asked = 0; asked < MostPerRun; asked += PageSize)
        {
            var page = await store.InFlightAsync(started - SettleAfter, started, last, PageSize, cancellationToken).ConfigureAwait(false);
            foreach (var booking in page)
            {
                await store.MarkAskedAsync(booking.Id, started, cancellationToken).ConfigureAwait(false);
                yield return booking;
            }

            if (page.Count < PageSize)
            {
                yield break;
            }

            last = page[^1];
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

    // Never the answer's body or the exception's text: they may hold personal data.
    [LoggerMessage(LogLevel.Warning, "Booking {BookingId} is still in flight, the supplier's answer did not settle it: {Reason}, status {Status}")]
    private static partial void LogUnanswered(ILogger logger, Guid bookingId, string reason, int? status);
}

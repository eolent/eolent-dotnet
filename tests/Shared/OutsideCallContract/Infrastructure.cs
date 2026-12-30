using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Bookings.Application;
using Eolent.Bookings.Domain;
using Eolent.Kernel.Data;
using Eolent.Kernel.Http;
using Eolent.Kernel.Outgoing;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Bookings.Infrastructure;

public sealed class BookingsModel : IModuleModel
{
    public void Configure(ModelBuilder modelBuilder)
        => modelBuilder.Entity<Booking>(b =>
        {
            b.ToTable("bookings_booking");
            b.Property(x => x.Item).HasMaxLength(200);
            b.Property(x => x.Note).HasMaxLength(200);
            b.Property(x => x.Reference).HasMaxLength(64);
            b.Property(x => x.SupplierNumber).HasMaxLength(64);
            b.Property(x => x.State).HasConversion<string>().HasMaxLength(16);
            b.HasIndex(x => new { x.TenantId, x.State, x.AskedAt, x.Id });
        });
}

public sealed class BookingStore(EolentDbContext context) : IBookingStore
{
    public Task<Booking?> FindAsync(Guid id, CancellationToken cancellationToken)
        => context.Set<Booking>().SingleOrDefaultAsync(b => b.Id == id, cancellationToken);

    // docs: begin paging
    public async Task<IReadOnlyList<Booking>> InFlightAsync(DateTimeOffset sentBefore, DateTimeOffset askedBefore, Booking? after, int limit, CancellationToken cancellationToken)
    {
        var due = context.Set<Booking>().AsNoTracking()
            .Where(b => b.State == BookingState.InFlight && b.SentAt < sentBefore && b.AskedAt < askedBefore);
        if (after is not null)
        {
            due = due.Where(b => b.AskedAt > after.AskedAt || (b.AskedAt == after.AskedAt && b.Id.CompareTo(after.Id) > 0));
        }

        return await due.OrderBy(b => b.AskedAt).ThenBy(b => b.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    // One column, set in the database: no new version, so nobody's edit is refused for it, and no audit entry every five minutes.
    public Task MarkAskedAsync(Guid id, DateTimeOffset at, CancellationToken cancellationToken)
        => context.Set<Booking>().Where(b => b.Id == id).ExecuteUpdateAsync(s => s.SetProperty(b => b.AskedAt, at), cancellationToken);

    // docs: end paging
}

/// <summary>The supplier over HTTP. The kernel's client gives the timeouts, never repeats the POST and names how a call failed.</summary>
public sealed class SupplierClient(HttpClient http) : ISupplier
{
    // docs: begin client
    public async Task<string> BookAsync(string reference, string item, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsJsonAsync("bookings", new { reference, item }, cancellationToken).ConfigureAwait(false);
        await response.EnsureSuccessOrThrowAsync(cancellationToken).ConfigureAwait(false);
        return await NumberAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> FindAsync(string reference, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(new Uri("bookings/" + Uri.EscapeDataString(reference), UriKind.Relative), cancellationToken).ConfigureAwait(false);
        try
        {
            await response.EnsureSuccessOrThrowAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OutgoingCallException failure) when (failure.StatusCode == HttpStatusCode.NotFound && SaysNoBooking(failure.ResponseBody, reference))
        {
            return null;
        }

        return await NumberAsync(response, cancellationToken).ConfigureAwait(false);
    }

    // The supplier's own "no such booking". Any other 404 (a wrong address, a proxy) says nothing about the booking.
    private static bool SaysNoBooking(string? body, string reference)
    {
        try
        {
            return JsonSerializer.Deserialize<Missing>(body ?? "null", JsonSerializerOptions.Web) is { Code: "booking_not_found" } missing
                && missing.Reference == reference;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task<string> NumberAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var booked = await response.Content.ReadFromJsonAsync<Booked>(cancellationToken).ConfigureAwait(false);
            return booked?.Number is { Length: > 0 } number ? number : throw new UnreadableAnswerException();
        }
        catch (Exception unreadable) when (unreadable is JsonException or NotSupportedException or InvalidOperationException)
        {
            throw new UnreadableAnswerException();
        }
    }

    // docs: end client
    private sealed record Missing(string? Code, string? Reference);

    private sealed record Booked(string Number);
}

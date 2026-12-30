using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Bookings.Application;
using Eolent.Bookings.Domain;
using Eolent.Kernel.Data;
using Eolent.Kernel.Http;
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
            b.HasIndex(x => new { x.TenantId, x.State, x.SentAt });
        });
}

public sealed class BookingStore(EolentDbContext context) : IBookingStore
{
    public Task<Booking?> FindAsync(Guid id, CancellationToken cancellationToken)
        => context.Set<Booking>().SingleOrDefaultAsync(b => b.Id == id, cancellationToken);

    public async Task<IReadOnlyList<Booking>> InFlightSinceAsync(DateTimeOffset before, int limit, CancellationToken cancellationToken)
        => await context.Set<Booking>().AsNoTracking()
            .Where(b => b.State == BookingState.InFlight && b.SentAt < before)
            .OrderBy(b => b.SentAt)
            .Take(limit)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
}

/// <summary>The supplier over HTTP. The kernel's client gives the timeouts, never repeats the POST and names how a call failed.</summary>
public sealed class SupplierClient(HttpClient http) : ISupplier
{
    // docs: begin client
    public async Task<string> BookAsync(string reference, string item, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsJsonAsync("bookings", new { reference, item }, cancellationToken).ConfigureAwait(false);
        await response.EnsureSuccessOrThrowAsync(cancellationToken).ConfigureAwait(false);
        return (await response.Content.ReadFromJsonAsync<Booked>(cancellationToken).ConfigureAwait(false))!.Number;
    }

    public async Task<string?> FindAsync(string reference, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(new Uri("bookings/" + Uri.EscapeDataString(reference), UriKind.Relative), cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await response.EnsureSuccessOrThrowAsync(cancellationToken).ConfigureAwait(false);
        return (await response.Content.ReadFromJsonAsync<Booked>(cancellationToken).ConfigureAwait(false))!.Number;
    }

    // docs: end client
    private sealed record Booked(string Number);
}

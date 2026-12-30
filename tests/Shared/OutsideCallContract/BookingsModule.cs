using System;
using Eolent.Bookings.Application;
using Eolent.Bookings.Infrastructure;
using Eolent.Kernel.Data;
using Eolent.Kernel.Http;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Bookings.Api;

public sealed class BookingsModule : EolentModule
{
    // docs: begin manifest
    private const string Manifest = """
        {
          "manifestVersion": "0.2",
          "name": "bookings",
          "version": "0.1.0",
          "entities": [{ "name": "Booking" }],
          "events": [
            { "name": "bookings.booking.confirmed", "direction": "publishes", "entity": "Booking" },
            { "name": "bookings.booking.refused", "direction": "publishes", "entity": "Booking" },
            { "name": "bookings.booking.unsettled", "direction": "publishes", "entity": "Booking" }
          ],
          "jobs": [{ "name": "Bookings.Jobs.Settle", "tenancy": "perTenant", "schedule": { "cron": "*/5 * * * *" } }]
        }
        """;

    // docs: end manifest
    public override ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(Manifest, "bookings", options);

    public override void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IModuleModel, BookingsModel>();
        services.AddScoped<IBookingStore, BookingStore>();
        services.AddScoped<ConfirmBooking>();
        services.AddEolentJob<SettleBookingsJob>("Bookings.Jobs.Settle");
        services.AddEolentHttpClient<ISupplier, SupplierClient>("Bookings.Supplier", o =>
        {
            o.BaseAddress = new Uri("https://supplier.example.com/");
            o.RetryDelay = TimeSpan.FromMilliseconds(1);
        });
    }
}

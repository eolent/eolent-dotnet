using System;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Infrastructure;
using Eolent.Kernel.Data;
using Eolent.Kernel.Modules;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eolent.Invoicing.Api;

/// <summary>
/// The Invoicing module: sales invoices, sellers with their number series, tax rates. Add it with <c>builder.AddModule(new InvoicingModule())</c> after the Parties module; the application's context must be given the module's
/// model (<c>IModuleModel</c>), which this registers. Map the operations with <c>endpoints.MapEolentInvoicing()</c> and call <c>AddEolentListQueries()</c> for their cursors.
/// </summary>
public sealed class InvoicingModule : EolentModule
{
    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, InvoicingModel>());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<IInvoiceStore, EfInvoiceStore>();
        services.TryAddScoped<IPrintLinkStore, EfPrintLinkStore>();
        services.TryAddScoped<PrintLinkService>();
        services.TryAddScoped<ISellerStore, EfSellerStore>();
        services.TryAddScoped<ITaxRateStore, EfTaxRateStore>();
        services.TryAddScoped<InvoiceService>();
        services.TryAddScoped<SellerService>();
        services.TryAddScoped<TaxRateService>();
        services.TryAddScoped<ICatalogStore, EfCatalogStore>();
        services.TryAddScoped<CatalogService>();
        services.TryAddScoped<IInvoicingMigrationGuard, CallerMigrationGuard>();
        services.TryAddScoped<MigrationService>();

        // Other modules use this one only through its Contracts project (ADR 0009).
        services.TryAddScoped<IInvoiceLookup>(static provider => provider.GetRequiredService<InvoiceService>());
        services.TryAddScoped<IInvoicingMigration>(static provider => provider.GetRequiredService<MigrationService>());
    }
}

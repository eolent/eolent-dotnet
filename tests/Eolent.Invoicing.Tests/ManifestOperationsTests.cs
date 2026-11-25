using System;
using System.IO;
using System.Linq;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Modules;
using Eolent.Invoicing.Api;
using Eolent.Parties.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Invoicing.Tests;

/// <summary>The manifest <c>operations</c> of the module are generated from its endpoints, never hand-written (decision MF1).</summary>
public sealed class ManifestOperationsTests
{
    private static readonly string[] Expected = ["invoicingCustomerGroupsCreate", "invoicingCustomerGroupsDeactivate", "invoicingCustomerGroupsGet", "invoicingCustomerGroupsList", "invoicingCustomerGroupsReactivate", "invoicingCustomerGroupsUpdate", "invoicingCustomerSettingsGet", "invoicingCustomerSettingsPut", "invoicingInvoiceLinesCreate", "invoicingInvoiceLinesDelete", "invoicingInvoiceLinesUpdate", "invoicingInvoicePrice", "invoicingInvoicesConfirm", "invoicingInvoicesCreate", "invoicingInvoicesDelete", "invoicingInvoicesDuplicate", "invoicingInvoicesGet", "invoicingInvoicesList", "invoicingInvoicesPreview", "invoicingInvoicesPrint", "invoicingInvoicesPrintLinkCreate", "invoicingPrintLinksOpen", "invoicingInvoicesUpdate", "invoicingPriceListsCreate", "invoicingPriceListsDeactivate", "invoicingPriceListsDelete", "invoicingPriceListsGet", "invoicingPriceListsList", "invoicingPriceListsReactivate", "invoicingPriceListsUpdate", "invoicingProductPricesCreate", "invoicingProductPricesDelete", "invoicingProductPricesList", "invoicingProductPricesUpdate", "invoicingProductsCreate", "invoicingProductsDeactivate", "invoicingProductsGet", "invoicingProductsList", "invoicingProductsReactivate", "invoicingProductsUpdate", "invoicingSellerBankAccountsCreate", "invoicingSellerBankAccountsMakeDefault", "invoicingSellerSeriesCreate", "invoicingSellersCreate", "invoicingSellersDeactivate", "invoicingSellersGet", "invoicingSellersList", "invoicingSellersReactivate", "invoicingSellersUpdate", "invoicingTaxRatesCreate", "invoicingTaxRatesDeactivate", "invoicingTaxRatesGet", "invoicingTaxRatesList", "invoicingTaxRatesReactivate", "invoicingTaxRatesUpdate", "invoicingUnitsCreate", "invoicingUnitsDeactivate", "invoicingUnitsGet", "invoicingUnitsList", "invoicingUnitsReactivate", "invoicingUnitsUpdate"];

    private static string ManifestPath()
    {
        // The solution is the nearest folder above the test output that holds the module (a repository clone or an application).
        var relative = Path.Combine("src", "Eolent.Invoicing", "Eolent.Invoicing.Api", "module.json");
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative)))
        {
            directory = directory.Parent;
        }

        return directory is null ? throw new InvalidOperationException(relative + " was not found above the test output.") : Path.Combine(directory.FullName, relative);
    }

    [Fact]
    public void The_manifest_lists_exactly_the_operations_the_endpoints_declare()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddEolent(b => b.AddModule(new Eolent.Parties.Api.PartiesModule()).AddModule(new InvoicingModule()));
        builder.Services.AddEolentListQueries();
        using var app = builder.Build();
        app.MapEolentParties();
        app.MapEolentInvoicing();
        var operations = OpenApiDocument.Operations(((IEndpointRouteBuilder)app).DataSources);

        // Run once with EOLENT_UPDATE_MANIFESTS=1 to rewrite module.json from the code.
        if (Environment.GetEnvironmentVariable("EOLENT_UPDATE_MANIFESTS") == "1")
        {
            if (ManifestOperations.Update(ManifestPath(), operations, "invoicing"))
            {
                // The module under test was loaded from the embedded copy, which only a build refreshes. A run that only updated must not go green by accident: build and run again to check.
                Assert.Fail("module.json was rewritten from the code. Build and run the tests again to check it.");
            }
        }

        var problems = ManifestOperations.Check(operations, app.Services.GetRequiredService<IModuleCatalog>());
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        Assert.Equal(Expected.Order(StringComparer.Ordinal), operations.Select(static o => o.OperationId).Where(static id => id.StartsWith("invoicing", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
    }
}

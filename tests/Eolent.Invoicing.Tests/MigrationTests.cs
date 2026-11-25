using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Persistence;

namespace Eolent.Invoicing.Tests;

/// <summary>The migration side (PRD N4, G1 to G4): an old confirmed invoice is loaded with its stored figures, and the check lists where they differ from the rules of the new module.</summary>
public sealed class MigrationTests
{
    private sealed class Guard(bool allowed) : IInvoicingMigrationGuard
    {
        public Task RequireAsync(CancellationToken cancellationToken) => allowed ? Task.CompletedTask : throw EolentException.Forbidden();
    }

    private static MigrationService Service(ServiceTests.Fixture f, bool allowed = true)
        => new(f.Invoices, f.SellerStore, f.RateStore, f.Companies, new Guard(allowed), f.Unit, new ServiceTests.Ids(), new ServiceTests.Clock());

    private static LegacyInvoice Legacy(ServiceTests.Fixture f, string id = "erp:1", string number = "20260001", decimal lineTotal = 100m, decimal percent = 21m, decimal? storedGrand = null, decimal? vat = null)
        => new(
            id, f.Seller.Id, ServiceTests.Fixture.CustomerCompany, number, "CZK", new DateOnly(2026, 10, 5), new DateOnly(2026, 9, 30), new DateOnly(2026, 10, 19), 14, 1m, false, "cs",
            lineTotal, storedGrand ?? lineTotal + (vat ?? Math.Round(lineTotal * percent / 100m, 2)), lineTotal, storedGrand ?? lineTotal + (vat ?? Math.Round(lineTotal * percent / 100m, 2)),
            [new LegacyLine(1, "Work", 1m, lineTotal, f.Standard.Id, percent)],
            [new LegacyVatRow(percent, lineTotal, vat ?? Math.Round(lineTotal * percent / 100m, 2), lineTotal, vat ?? Math.Round(lineTotal * percent / 100m, 2))]);

    [Fact]
    [Trait("requirement", "G2")]
    [Trait("requirement", "G4")]
    public async Task An_old_confirmed_invoice_is_loaded_with_its_number_and_stored_figures_and_a_frozen_snapshot_without_taking_a_number()
    {
        var f = new ServiceTests.Fixture();
        var id = await Service(f).ImportInvoiceAsync(Legacy(f), CancellationToken.None);
        var invoice = await f.Invoices.GetAsync(id, CancellationToken.None);
        Assert.Equal((InvoiceStatuses.Confirmed, "20260001", true, "erp:1"), (invoice!.Status, invoice.DocumentNumber, invoice.LegacyNumber, invoice.LegacyId));
        Assert.Equal((100m, 121m, 100m, 121m), (invoice.TotalLines, invoice.GrandTotal, invoice.TotalLinesAccounting, invoice.GrandTotalAccounting));
        Assert.Equal(SnapshotSources.Migration, invoice.SnapshotSource);
        Assert.Contains("Customer Ltd", invoice.Snapshot, StringComparison.Ordinal);
        Assert.Equal((21m, 121m), (invoice.VatRows[0].RatePercent, invoice.VatRows[0].Total));
        Assert.Empty(f.Sequences.Rows);
        Assert.Null(invoice.NumberSequenceKey);
        Assert.Equal(id, (await f.Invoicing.GetAsync(id, CancellationToken.None))!.Id);
    }

    [Fact]
    [Trait("requirement", "G2")]
    public async Task Loading_the_same_invoice_again_changes_nothing_and_a_used_number_or_a_missing_party_is_refused()
    {
        var f = new ServiceTests.Fixture();
        var service = Service(f);
        var first = await service.ImportInvoiceAsync(Legacy(f), CancellationToken.None);
        Assert.Equal(first, await service.ImportInvoiceAsync(Legacy(f), CancellationToken.None));
        Assert.Single(f.Invoices.Rows);
        Assert.Equal(first, await service.ResolveInvoiceAsync("erp:1", CancellationToken.None));
        Assert.Null(await service.ResolveInvoiceAsync("erp:99", CancellationToken.None));
        var clash = await Assert.ThrowsAsync<EolentValidationException>(() => service.ImportInvoiceAsync(Legacy(f, "erp:2", "20260001"), CancellationToken.None));
        Assert.Equal("Invoicing.Legacy.NumberExists", Assert.Single(clash.Items).Code);
        await Assert.ThrowsAsync<EolentValidationException>(() => service.ImportInvoiceAsync(Legacy(f, "erp:3", "20260003") with { SellerId = Guid.NewGuid() }, CancellationToken.None));
        await Assert.ThrowsAsync<EolentValidationException>(() => service.ImportInvoiceAsync(Legacy(f, "erp:4", "20260004") with { CustomerCompanyId = Guid.NewGuid() }, CancellationToken.None));
        await Assert.ThrowsAsync<EolentValidationException>(() => service.ImportInvoiceAsync(Legacy(f, "erp:5", "20260005") with { Lines = [new LegacyLine(1, "x", 1m, 1m, Guid.NewGuid(), 21m)] }, CancellationToken.None));
        await Assert.ThrowsAsync<EolentValidationException>(() => service.ImportInvoiceAsync(Legacy(f, new string('x', 101), "20260006"), CancellationToken.None));
        Assert.Single(f.Invoices.Rows);
    }

    [Fact]
    [Trait("requirement", "G1")]
    public async Task The_migration_side_is_closed_to_a_caller_without_the_host_permission()
    {
        var f = new ServiceTests.Fixture();
        var service = Service(f, allowed: false);
        await Assert.ThrowsAsync<EolentException>(() => service.ImportInvoiceAsync(Legacy(f), CancellationToken.None));
        await Assert.ThrowsAsync<EolentException>(() => service.ResolveInvoiceAsync("erp:1", CancellationToken.None));
        await Assert.ThrowsAsync<EolentException>(() => service.FindDifferencesAsync(10, null, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "G3")]
    public async Task The_check_lists_an_invoice_whose_stored_figures_differ_by_more_than_one_smallest_unit_and_leaves_the_old_midpoint_cases_alone()
    {
        var f = new ServiceTests.Fixture();
        var service = Service(f);

        // Old example 7b: 0.50 at 21 %: the old system stored VAT 0.10 and a grand total of 0.60 (ties to even); the new rule gives 0.11 and 0.61. One smallest unit: not a difference.
        await service.ImportInvoiceAsync(Legacy(f, "erp:7b", "20260010", 0.50m, 21m, 0.60m, 0.10m), CancellationToken.None);

        // An invoice whose stored VAT is plainly wrong (a hand-made change in the old data) is listed.
        await service.ImportInvoiceAsync(Legacy(f, "erp:bad", "20260011", 100m, 21m, 150m, 50m), CancellationToken.None);
        var differences = (await service.FindDifferencesAsync(100, null, CancellationToken.None)).Items;
        Assert.All(differences, d => Assert.Equal("20260011", d.DocumentNumber));
        Assert.Contains(differences, static d => d.Field == "grandTotal" && d.Stored == 150m && d.Recomputed == 121m);
        Assert.Contains(differences, static d => d.Field == "vat:21" && d.Stored == 50m && d.Recomputed == 21m);
    }

    [Fact]
    [Trait("requirement", "G3")]
    public async Task The_scan_names_where_to_continue_so_a_page_without_differences_is_not_the_end()
    {
        var f = new ServiceTests.Fixture();
        var service = Service(f);
        await service.ImportInvoiceAsync(Legacy(f, "erp:a", "20260040"), CancellationToken.None);
        await service.ImportInvoiceAsync(Legacy(f, "erp:b", "20260041"), CancellationToken.None);
        await service.ImportInvoiceAsync(Legacy(f, "erp:c", "20260042", 100m, 21m, 150m, 50m), CancellationToken.None);
        var seen = new System.Collections.Generic.List<string>();
        Guid? after = null;
        var pages = 0;
        do
        {
            var page = await service.FindDifferencesAsync(1, after, CancellationToken.None);
            seen.AddRange(page.Items.Select(static d => d.DocumentNumber));
            after = page.NextAfter;
            pages++;
        }
        while (after is not null && pages < 10);
        Assert.Equal(("20260042", 4), (seen.First(), pages));
        Assert.Null((await service.FindDifferencesAsync(10, null, CancellationToken.None)).NextAfter);
    }

    [Fact]
    [Trait("requirement", "G3")]
    public async Task A_rate_with_no_stored_row_and_no_vat_is_not_a_difference()
    {
        var f = new ServiceTests.Fixture();
        var service = Service(f);
        await service.ImportInvoiceAsync(Legacy(f, "erp:z", "20260050", 100m, 0m) with { VatRows = [] }, CancellationToken.None);
        Assert.Empty((await service.FindDifferencesAsync(10, null, CancellationToken.None)).Items);
    }

    [Fact]
    [Trait("requirement", "G3")]
    public async Task A_stored_vat_row_of_a_rate_the_recomputation_does_not_produce_is_listed()
    {
        var f = new ServiceTests.Fixture();
        var service = Service(f);
        await service.ImportInvoiceAsync(Legacy(f, "erp:stray", "20260020") with { VatRows = [new LegacyVatRow(21m, 100m, 21m, 100m, 21m), new LegacyVatRow(12m, 0m, 7m, 0m, 7m)] }, CancellationToken.None);
        var differences = (await service.FindDifferencesAsync(100, null, CancellationToken.None)).Items;
        var stray = Assert.Single(differences);
        Assert.Equal(("vat:12", 7m, 0m), (stray.Field, stray.Stored, stray.Recomputed));
    }

    // The unique index on the legacy id lets one of two loads at the same time win; the other commit fails and answers with the winner's invoice.
    private sealed class LosingUnit(ServiceTests.Invoices invoices, Invoice winner) : IUnitOfWork
    {
        public Task CommitAsync(CancellationToken cancellationToken)
        {
            invoices.Rows.Clear();
            invoices.Rows.Add(winner);
            throw new UniqueViolationException("duplicate key");
        }
    }

    private sealed class ViolatingUnit : IUnitOfWork
    {
        public Task CommitAsync(CancellationToken cancellationToken) => throw new UniqueViolationException("duplicate document number");
    }

    [Fact]
    [Trait("requirement", "G2")]
    public async Task A_violation_of_another_index_with_no_winner_for_the_legacy_id_is_rethrown_and_discards_the_invoice()
    {
        var f = new ServiceTests.Fixture();
        var service = new MigrationService(f.Invoices, f.SellerStore, f.RateStore, f.Companies, new Guard(true), new ViolatingUnit(), new ServiceTests.Ids(), new ServiceTests.Clock());

        await Assert.ThrowsAsync<UniqueViolationException>(() => service.ImportInvoiceAsync(Legacy(f), CancellationToken.None));

        Assert.Single(f.Invoices.Discarded);
    }

    private sealed class FailingUnit : IUnitOfWork
    {
        public Task CommitAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("disk full");
    }

    [Fact]
    [Trait("requirement", "G2")]
    public async Task Two_loads_of_the_same_invoice_at_the_same_time_answer_with_the_one_that_won()
    {
        var f = new ServiceTests.Fixture();
        var first = await Service(f).ImportInvoiceAsync(Legacy(f), CancellationToken.None);
        var winner = f.Invoices.Rows.Single();
        f.Invoices.Rows.Clear();
        var loser = new MigrationService(f.Invoices, f.SellerStore, f.RateStore, f.Companies, new Guard(true), new LosingUnit(f.Invoices, winner), new ServiceTests.Ids(), new ServiceTests.Clock());
        Assert.Equal(first, await loser.ImportInvoiceAsync(Legacy(f), CancellationToken.None));
        Assert.Single(f.Invoices.Discarded);
        // A failure that is not a duplicate (no invoice with this legacy id appears) stays a failure.
        f.Invoices.Rows.Clear();
        var other = new MigrationService(f.Invoices, f.SellerStore, f.RateStore, f.Companies, new Guard(true), new FailingUnit(), new ServiceTests.Ids(), new ServiceTests.Clock());
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.ImportInvoiceAsync(Legacy(f, "erp:ok", "20260030"), CancellationToken.None));
        Assert.Equal(2, f.Invoices.Discarded.Count);
    }

    [Theory]
    [Trait("requirement", "N4")]
    [InlineData("{yyyy}{counter:0000}", 2026, new[] { "20260001", "20260042", "20250099", "INV-9" }, 43)]
    [InlineData("{yyyy}{counter:0000}", 2027, new[] { "20260042" }, 1)]
    [InlineData("INV{counter:000}", 2026, new[] { "INV007", "INV1234", "INV5", "XINV999" }, 1235)]
    [InlineData("{counter:0}", 2026, new string[0], 1)]
    public void A_new_series_starts_above_the_highest_old_number_of_its_own_shape(string format, int year, string[] legacy, long expected)
        => Assert.Equal(expected, LegacyNumbers.FirstFreeCounter(format, year, legacy));

    [Fact]
    [Trait("requirement", "N4")]
    public async Task A_series_started_above_the_old_numbers_does_not_reissue_them()
    {
        var f = new ServiceTests.Fixture();
        await Service(f).ImportInvoiceAsync(Legacy(f, "erp:1", "20260042"), CancellationToken.None);
        var first = LegacyNumbers.FirstFreeCounter("{yyyy}{counter:0000}", 2026, f.Invoices.Rows.Select(static i => i.DocumentNumber!));
        Assert.Equal(43, first);
        await f.SellerService.AddSeriesAsync(f.Seller, new CreateSeries("{yyyy}/{counter:0000}", first), CancellationToken.None);
        Assert.Equal("2026/0043", (await f.ConfirmedAsync(new DateOnly(2026, 11, 24))).DocumentNumber);
    }
}

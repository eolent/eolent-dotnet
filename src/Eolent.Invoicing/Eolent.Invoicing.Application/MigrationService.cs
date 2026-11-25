using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Contracts;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;
using Eolent.Parties.Contracts;

namespace Eolent.Invoicing.Application;

/// <summary>Lets only a host principal with <c>Invoicing.Migration.Resolve</c> use the migration side (PRD section 6).</summary>
public interface IInvoicingMigrationGuard
{
    /// <summary>Throws <c>403 Eolent.Forbidden</c> unless the caller may use the migration side.</summary>
    Task RequireAsync(CancellationToken cancellationToken);
}

/// <summary>The migration side of the module (PRD G1 to G4): old confirmed invoices are loaded as they are, and the check lists where the stored figures differ from the rules of PRD I3.</summary>
public sealed class MigrationService : IInvoicingMigration
{
    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web);

    private readonly IInvoiceStore _invoices;
    private readonly ISellerStore _sellers;
    private readonly ITaxRateStore _rates;
    private readonly ICompanyLookup _companies;
    private readonly IInvoicingMigrationGuard _guard;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;

    /// <summary>Creates the service.</summary>
    public MigrationService(IInvoiceStore invoices, ISellerStore sellers, ITaxRateStore rates, ICompanyLookup companies, IInvoicingMigrationGuard guard, IUnitOfWork unit, IIdGenerator ids, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(invoices);
        ArgumentNullException.ThrowIfNull(sellers);
        ArgumentNullException.ThrowIfNull(rates);
        ArgumentNullException.ThrowIfNull(companies);
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        _invoices = invoices;
        _sellers = sellers;
        _rates = rates;
        _companies = companies;
        _guard = guard;
        _unit = unit;
        _ids = ids;
        _time = time;
    }

    /// <inheritdoc />
    public async Task<Guid?> ResolveInvoiceAsync(string legacyId, CancellationToken cancellationToken)
    {
        await _guard.RequireAsync(cancellationToken).ConfigureAwait(false);
        return await _invoices.FindByLegacyIdAsync(Check(legacyId), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Guid> ImportInvoiceAsync(LegacyInvoice invoice, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        await _guard.RequireAsync(cancellationToken).ConfigureAwait(false);
        var legacyId = Check(invoice.LegacyId);
        if (await _invoices.FindByLegacyIdAsync(legacyId, cancellationToken).ConfigureAwait(false) is { } loaded)
        {
            return loaded;
        }

        if (string.IsNullOrWhiteSpace(invoice.DocumentNumber) || invoice.DocumentNumber.Length > 255 || !InvoicingRules.IsCurrency(invoice.Currency) || invoice.ConversionRate <= 0m)
        {
            throw new EolentValidationException([ValidationItem.Invalid("invoice")]);
        }

        var seller = await _sellers.GetAsync(invoice.SellerId, cancellationToken).ConfigureAwait(false) ?? throw new EolentValidationException([new ValidationItem("Invoicing.Legacy.SellerNotLoaded", "sellerId")]);
        var customer = await _companies.GetAsync(invoice.CustomerCompanyId, cancellationToken).ConfigureAwait(false) ?? throw new EolentValidationException([new ValidationItem("Invoicing.Legacy.CustomerNotLoaded", "customerCompanyId")]);
        var sellerParty = await _companies.GetAsync(seller.CompanyId, cancellationToken).ConfigureAwait(false) ?? throw new EolentValidationException([new ValidationItem("Invoicing.Legacy.SellerNotLoaded", "sellerId")]);
        if (await _invoices.DocumentNumberExistsAsync(seller.Id, invoice.DocumentNumber, cancellationToken).ConfigureAwait(false))
        {
            throw new EolentValidationException([new ValidationItem("Invoicing.Legacy.NumberExists", "documentNumber")]);
        }

        foreach (var rateId in invoice.Lines.Select(static l => l.TaxRateId).Distinct())
        {
            if (await _rates.GetAsync(rateId, cancellationToken).ConfigureAwait(false) is null)
            {
                throw new EolentValidationException([new ValidationItem("Invoicing.Legacy.TaxRateNotLoaded", "taxRateId")]);
            }
        }

        var now = _time.GetUtcNow();
        var loadedInvoice = new Invoice
        {
            Id = _ids.NewId(),
            SellerId = seller.Id,
            CustomerCompanyId = customer.Id,
            Currency = invoice.Currency,
            IssueDate = invoice.IssueDate,
            TaxPointDate = invoice.TaxPointDate,
            DueDate = invoice.DueDate,
            PaymentTermDays = invoice.PaymentTermDays,
            PrintLanguage = invoice.PrintLanguage,
            IsReverseCharge = invoice.IsReverseCharge,
            ConversionRate = invoice.ConversionRate,
            Status = InvoiceStatuses.Confirmed,
            DocumentNumber = invoice.DocumentNumber,
            ConfirmedAt = now,
            TotalLines = invoice.TotalLines,
            GrandTotal = invoice.GrandTotal,
            TotalLinesAccounting = invoice.TotalLinesAccounting,
            GrandTotalAccounting = invoice.GrandTotalAccounting,
            LegacyNumber = true,
            LegacyId = legacyId,
            SnapshotSource = SnapshotSources.Migration,
            Snapshot = JsonSerializer.Serialize(new InvoiceSnapshot(Party(sellerParty), Party(customer), null), SnapshotJson),
            CreatedAt = now,
            UpdatedAt = now,
        };
        _invoices.Add(loadedInvoice);
        foreach (var line in invoice.Lines)
        {
            var added = new InvoiceLine
            {
                Id = _ids.NewId(),
                InvoiceId = loadedInvoice.Id,
                Position = line.Position,
                Narration = string.IsNullOrWhiteSpace(line.Narration) ? "-" : line.Narration.Trim(),
                Quantity = line.Quantity,
                TaxRateId = line.TaxRateId,
                TaxRatePercent = line.TaxRatePercent,
                LineTotal = line.LineTotal,
                CreatedAt = now,
            };
            loadedInvoice.Lines.Add(added);
            _invoices.AddLine(added);
        }

        foreach (var row in invoice.VatRows)
        {
            var added = new InvoiceVatRow
            {
                Id = _ids.NewId(),
                InvoiceId = loadedInvoice.Id,
                RatePercent = row.RatePercent,
                Base = row.Base,
                Vat = row.Vat,
                Total = row.Base + row.Vat,
                BaseAccounting = row.BaseAccounting,
                VatAccounting = row.VatAccounting,
                TotalAccounting = row.BaseAccounting + row.VatAccounting,
            };
            loadedInvoice.VatRows.Add(added);
            _invoices.AddVatRow(added);
        }

        try
        {
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The provider's duplicate-key exception is not visible here; the re-read below decides whether it was that.
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            // Two loads of the same old invoice at the same time: the unique index on the legacy id let one commit win. The loser answers with the winner's invoice (the loading is idempotent);
            // any other failure finds no invoice with this legacy id and goes on as it was.
            // Either way this invoice was not saved: forget it, so the next load in the same unit of work does not insert it again.
            _invoices.Discard(loadedInvoice);
            if (await _invoices.FindByLegacyIdAsync(legacyId, cancellationToken).ConfigureAwait(false) is { } winner && winner != loadedInvoice.Id)
            {
                return winner;
            }

            throw;
        }

        return loadedInvoice.Id;
    }

    /// <inheritdoc />
    public async Task<MigrationDifferencePage> FindDifferencesAsync(int limit, Guid? after, CancellationToken cancellationToken)
    {
        await _guard.RequireAsync(cancellationToken).ConfigureAwait(false);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, IInvoiceLookup.MaxItems);
        var differences = new List<MigrationDifference>();
        var scanned = await _invoices.ListLegacyAsync(limit, after, cancellationToken).ConfigureAwait(false);
        foreach (var invoice in scanned)
        {
            differences.AddRange(Differences(invoice));
        }

        return new MigrationDifferencePage(differences, scanned.Count >= limit ? scanned[^1].Id : null);
    }

    /// <summary>The differences between the stored figures of an invoice and the recomputation by the rules of PRD I3, larger than one smallest unit (PRD G3).</summary>
    public static IReadOnlyList<MigrationDifference> Differences(Invoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        var totals = invoice.Calculate();
        var found = new List<MigrationDifference>();
        void Compare(string field, decimal? stored, decimal recomputed)
        {
            if (stored is not { } value || Math.Abs(value - recomputed) > 0.01m)
            {
                found.Add(new MigrationDifference(invoice.Id, invoice.DocumentNumber ?? string.Empty, field, stored ?? 0m, recomputed));
            }
        }

        Compare("totalLines", invoice.TotalLines, totals.TotalLines);
        Compare("grandTotal", invoice.GrandTotal, totals.GrandTotal);
        foreach (var row in totals.Rows)
        {
            var stored = invoice.VatRows.FirstOrDefault(r => r.RatePercent == row.RatePercent);
            Compare("vat:" + row.RatePercent.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), stored?.Vat ?? 0m, row.Vat);
        }

        // A stored row of a rate the recomputation does not produce (a stray or wrong row in the old data) is a difference too: the recomputed VAT of that rate is nothing.
        foreach (var stray in invoice.VatRows.Where(r => totals.Rows.All(t => t.RatePercent != r.RatePercent)))
        {
            Compare("vat:" + stray.RatePercent.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), stray.Vat, 0m);
        }

        return found;
    }

    private static string Check(string legacyId)
        => string.IsNullOrWhiteSpace(legacyId) || legacyId.Length > 100 ? throw new EolentValidationException([ValidationItem.Invalid("legacyId")]) : legacyId;

    private static PartySnapshot Party(CompanyInfo company) => new(company.Id, company.Name, company.RegistrationNumber, company.TaxNumber, company.Country, company.Email, company.PrimaryAddress);
}

using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;

namespace Eolent.Invoicing.Application;

/// <summary>Reads and writes the print links (PRD I12). The data layer decides how a link is consumed atomically.</summary>
public interface IPrintLinkStore
{
    /// <summary>Starts tracking a new link.</summary>
    void Add(PrintLink link);

    /// <summary>The link with this hash, whatever its tenant, or null.</summary>
    Task<PrintLink?> FindByHashAsync(byte[] tokenHash, CancellationToken cancellationToken);

    /// <summary>Marks the link used if, and only if, it is not used and has not expired at <paramref name="now"/>: one atomic step. True when this caller consumed it.</summary>
    Task<bool> TryConsumeAsync(Guid id, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Removes the links that expired before <paramref name="before"/>.</summary>
    Task PurgeAsync(DateTimeOffset before, CancellationToken cancellationToken);
}

/// <summary>A new print link: the secret part of the URL (shown once) and when it stops being valid.</summary>
/// <param name="Token">The secret.</param>
/// <param name="ExpiresAt">When the link expires.</param>
public sealed record CreatedPrintLink(string Token, DateTimeOffset ExpiresAt);

/// <summary>The print link of a confirmed invoice (PRD I12): a one-minute, single-use URL that opens the printable page without a bearer header.</summary>
public sealed class PrintLinkService
{
    private readonly IPrintLinkStore _links;
    private readonly IInvoiceStore _invoices;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly ITenantContext _tenant;
    private readonly ITenantDirectory _tenants;

    /// <summary>Creates the service.</summary>
    public PrintLinkService(IPrintLinkStore links, IInvoiceStore invoices, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, ITenantContext tenant, ITenantDirectory tenants)
    {
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(invoices);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(tenants);
        _links = links;
        _invoices = invoices;
        _unit = unit;
        _ids = ids;
        _time = time;
        _tenant = tenant;
        _tenants = tenants;
    }

    /// <summary>Creates a print link for a confirmed invoice of the current tenant (I12a): a draft is a conflict.</summary>
    public async Task<CreatedPrintLink> CreateAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        if (invoice.IsDraft)
        {
            throw EolentException.Of("Invoicing.Invoice.NotConfirmed", 409);
        }

        var now = _time.GetUtcNow();
        await _links.PurgeAsync(now - TimeSpan.FromDays(1), cancellationToken).ConfigureAwait(false);
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var link = new PrintLink
        {
            Id = _ids.NewId(),
            TenantId = _tenant.RequireTenantId(),
            InvoiceId = invoice.Id,
            TokenHash = SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(token)),
            CreatedAt = now,
            ExpiresAt = now + PrintLink.Lifetime,
        };
        _links.Add(link);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new CreatedPrintLink(token, link.ExpiresAt);
    }

    /// <summary>
    /// Opens the link: answers the invoice and consumes the link in one atomic step, or null when the link is unknown, used or expired, or its tenant is not active (I12c: the caller answers <c>410</c> for all of
    /// them). The invoice is loaded in the link's tenant, the caller has none of its own, and it is loaded <b>before</b> the link is consumed, so a failed read leaves the link usable.
    /// </summary>
    public async Task<Invoice?> OpenAsync(string token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128)
        {
            return null;
        }

        var link = await _links.FindByHashAsync(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(token)), cancellationToken).ConfigureAwait(false);
        if (link is null || link.UsedAt is not null || link.ExpiresAt <= _time.GetUtcNow())
        {
            return null;
        }

        // The request has no tenant resolution of its own: the tenant of the link must exist and be active, like for any request in it.
        if (await _tenants.FindByIdAsync(link.TenantId, cancellationToken).ConfigureAwait(false) is not { Status: TenantStatus.Active })
        {
            return null;
        }

        Invoice? invoice;
        using (AmbientTenantContext.Use(link.TenantId))
        {
            invoice = await _invoices.GetAsync(link.InvoiceId, cancellationToken).ConfigureAwait(false);
        }

        // Of two requests at once both load the invoice; exactly one consumes the link and gets the page.
        return invoice is null || invoice.IsDraft || !await _links.TryConsumeAsync(link.Id, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false) ? null : invoice;
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

using System;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

// In the namespace of its module, so that its changes are audited.
namespace Eolent.Sales.Domain;

public sealed class Customer : ITenantScoped, IVersioned, ISoftDeletable
{
    public bool IsDeleted { get; set; }

    public DateTimeOffset? DeletedAt { get; set; }

    public Guid? DeletedBy { get; set; }

    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public string Code { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Note { get; set; }

    public JsonField? Profile { get; set; }

    public decimal InvoiceTotal { get; set; }

    public Guid? ReferredById { get; set; }

    public Guid? SellerId { get; set; }

    public string Version { get; set; } = string.Empty;
}

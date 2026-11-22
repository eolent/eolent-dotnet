using System;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Monetary;
using Eolent.Kernel.Tenants;

namespace Eolent.Billing.Domain;

public sealed class Invoice : ITenantScoped, IVersioned
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid TenantId { get; set; }

    public string Number { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;
}

public sealed class Currency
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public string Code { get; set; } = string.Empty;
}

/// <summary>Holds amounts of money: the contract of the money mapping.</summary>
public sealed class Charge : ITenantScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid TenantId { get; set; }

    public Money Price { get; set; }

    public Money Tax { get; set; }
}

/// <summary>Declared tenantScoped in the manifest but written without ITenantScoped, to prove the model check refuses it.</summary>
public sealed class Receipt
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
}

/// <summary>Tenant-scoped, but added to the model after base.OnModelCreating: the isolation must still apply.</summary>
public sealed class LateEntity : ITenantScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid TenantId { get; set; }
}

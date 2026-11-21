using System;
using Eolent.Kernel.Tenants;

namespace Eolent.Shop.Domain;

public sealed class Customer : ITenantScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid TenantId { get; set; }

    public string Name { get; set; } = string.Empty;
}

public sealed class Region
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public string Name { get; set; } = string.Empty;
}

using System;
using System.Collections.Generic;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Monetary;
using Eolent.Kernel.Numbering;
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

/// <summary>A row with a value of each type a list sorts and filters by: the contract of the list order.</summary>
public sealed class Listed : ITenantScoped
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid TenantId { get; set; }

    public string Title { get; set; } = string.Empty;

    public decimal Amount { get; set; }

    public DateOnly Day { get; set; }

    public DateTimeOffset At { get; set; }

    public int? Rank { get; set; }

    public string? Note { get; set; }
}

/// <summary>Holds amounts of money: the contract of the money mapping.</summary>
public sealed class Charge : ITenantScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid TenantId { get; set; }

    public Money Price { get; set; }

    public Money Tax { get; set; }
}

/// <summary>Takes its number from a gap-free series when it is saved: the contract of the sequence service.</summary>
public sealed class Ticket : ITenantScoped, IRequiresNumber
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid TenantId { get; set; }

    public string Series { get; set; } = "tickets";

    public long? Counter { get; set; }

    public string? NumberSequenceKey { get; private set; }

    public void Request(string key) => NumberSequenceKey = key;

    public void AssignNumber(long counter)
    {
        Counter = counter;
        NumberSequenceKey = null;
    }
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

/// <summary>Has a code that is unique per tenant: the contract of the typed unique violation.</summary>
public sealed class Account : ITenantScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid TenantId { get; set; }

    public string Code { get; set; } = string.Empty;
}

/// <summary>Tenant data with a unique rule that leaves the tenant out, which is a fault of a module: the contract of the typed unique violation says so.</summary>
public sealed class Badge : ITenantScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid TenantId { get; set; }

    public string Code { get; set; } = string.Empty;
}

/// <summary>A tenant-scoped record with two tables beside its own, neither with a tenant column: its owned labels and the link table of its topics.</summary>
public sealed class Card : ITenantScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid TenantId { get; set; }

    public List<CardLabel> Labels { get; } = [];

    public List<Topic> Topics { get; } = [];
}

/// <summary>A label of a card: an owned collection.</summary>
public sealed class CardLabel
{
    public string Text { get; set; } = string.Empty;

    public string Color { get; set; } = string.Empty;
}

/// <summary>A topic a card is linked to.</summary>
public sealed class Topic : ITenantScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid TenantId { get; set; }

    public List<Card> Cards { get; } = [];
}

/// <summary>A tenant-scoped record that is soft-deleted (hub ADR 0039): the contract of the soft delete filter, the conversion, the purge and restore.</summary>
public sealed class Memo : ITenantScoped, IVersioned, ISoftDeletable
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid TenantId { get; set; }

    public string Code { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public bool IsDeleted { get; set; }

    public DateTimeOffset? DeletedAt { get; set; }

    public Guid? DeletedBy { get; set; }
}

/// <summary>A record with JSON fields: one that is required and one that is not.</summary>
public sealed class Profile : ITenantScoped, IVersioned
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public JsonField Data { get; set; } = JsonField.Parse("{}");

    public JsonField? Extra { get; set; }

    public string Version { get; set; } = string.Empty;
}

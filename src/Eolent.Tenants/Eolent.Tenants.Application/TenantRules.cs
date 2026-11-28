using System;
using Eolent.Tenants.Domain;
using FluentValidation;

namespace Eolent.Tenants.Application;

/// <summary>The first administrator named when a tenant is created.</summary>
/// <param name="Email">The e-mail address the identity module invites.</param>
public sealed record AdministratorRequest(string Email);

/// <summary>What a client sends to create a tenant.</summary>
/// <param name="Slug">The DNS label that selects the tenant by host name.</param>
/// <param name="Name">The display name.</param>
/// <param name="Administrator">The first administrator, or null.</param>
public sealed record CreateTenant(string Slug, string Name, AdministratorRequest? Administrator = null);

/// <summary>What a client sends to change a tenant: a JSON Merge Patch, so an absent property is left alone.</summary>
public sealed class UpdateTenant
{
    /// <summary>The new name, or null to leave it alone.</summary>
    public string? Name { get; init; }

    /// <summary>The new slug, or null to leave it alone.</summary>
    public string? Slug { get; init; }
}

/// <summary>The rules shared by create and change.</summary>
public static class TenantRuleLimits
{
    /// <summary>The longest display name.</summary>
    public const int NameLength = 200;

    /// <summary>The longest e-mail address (RFC 5321).</summary>
    public const int EmailLength = 254;
}

/// <summary>The rules of a new tenant.</summary>
public sealed class CreateTenantValidator : AbstractValidator<CreateTenant>
{
    /// <summary>Creates the validator.</summary>
    public CreateTenantValidator()
    {
        RuleFor(static e => e.Slug).Must(static s => TenantSlugRules.IsValid(s)).WithErrorCode("Invalid");
        RuleFor(static e => e.Name).NotEmpty().MaximumLength(TenantRuleLimits.NameLength);
        When(static e => e.Administrator is not null, () => RuleFor(static e => e.Administrator!.Email)
            .NotEmpty().MaximumLength(TenantRuleLimits.EmailLength).EmailAddress());
    }
}

/// <summary>The same rules for a change.</summary>
public sealed class UpdateTenantValidator : AbstractValidator<UpdateTenant>
{
    /// <summary>Creates the validator.</summary>
    public UpdateTenantValidator()
    {
        When(static e => e.Name is not null, () => RuleFor(static e => e.Name!).NotEmpty().MaximumLength(TenantRuleLimits.NameLength));
        When(static e => e.Slug is not null, () => RuleFor(static e => e.Slug!).Must(static s => TenantSlugRules.IsValid(s)).WithErrorCode("Invalid"));
    }
}

/// <summary>Settings of the module (configuration section <c>Tenants</c>).</summary>
public sealed class TenantsOptions
{
    /// <summary>The longest cache duration the directory accepts.</summary>
    public static readonly TimeSpan MaxDirectoryCacheDuration = TimeSpan.FromSeconds(60);

    /// <summary>How long the directory keeps a tenant before it asks the store again (default 10 seconds, 0 to 60 seconds; 0 reads every time).</summary>
    public TimeSpan DirectoryCacheDuration { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a slug that a rename gave up stays unavailable to other tenants. Unset: <c>max(60 seconds, DirectoryCacheDuration + 30 seconds)</c>.</summary>
    public TimeSpan? SlugReuseCooldown { get; set; }

    /// <summary>How long the address of a first administrator waits for the identity module (default 24 hours).</summary>
    public TimeSpan PendingAdministratorLifetime { get; set; } = TimeSpan.FromHours(24);

    /// <summary>The first tenant of a new installation (configuration section <c>Tenants:Bootstrap</c>).</summary>
    public TenantsBootstrapOptions Bootstrap { get; set; } = new();

    /// <summary>The cooldown in force.</summary>
    public TimeSpan EffectiveSlugReuseCooldown => SlugReuseCooldown ?? Max(TimeSpan.FromSeconds(60), DirectoryCacheDuration + TimeSpan.FromSeconds(30));

    /// <summary>The problems with these settings; empty when they are valid.</summary>
    public System.Collections.Generic.IReadOnlyList<string> Problems()
    {
        var problems = new System.Collections.Generic.List<string>();
        if (DirectoryCacheDuration < TimeSpan.Zero || DirectoryCacheDuration > MaxDirectoryCacheDuration)
        {
            problems.Add("Tenants:DirectoryCacheDuration must be between 0 and 60 seconds.");
        }

        if (SlugReuseCooldown is { } cooldown && cooldown < DirectoryCacheDuration + TimeSpan.FromSeconds(30))
        {
            problems.Add("Tenants:SlugReuseCooldown must be at least Tenants:DirectoryCacheDuration plus 30 seconds.");
        }

        if (PendingAdministratorLifetime <= TimeSpan.Zero)
        {
            problems.Add("Tenants:PendingAdministratorLifetime must be positive.");
        }

        if (Bootstrap.Enabled)
        {
            if (!TenantSlugRules.IsValid(Bootstrap.Slug))
            {
                problems.Add("Tenants:Bootstrap:Slug must be a valid slug (lower case letters, digits and hyphens, 3 to 63 characters) when Tenants:Bootstrap:Enabled is true.");
            }

            if (string.IsNullOrWhiteSpace(Bootstrap.Name))
            {
                problems.Add("Tenants:Bootstrap:Name is required when Tenants:Bootstrap:Enabled is true.");
            }

            if (Bootstrap.Id == Guid.Empty)
            {
                problems.Add("Tenants:Bootstrap:Id must not be the empty GUID.");
            }
        }

        return problems;
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}

/// <summary>The first tenant of a new installation: created at startup when the tenants table is empty. Off unless <see cref="Enabled"/>.</summary>
public sealed class TenantsBootstrapOptions
{
    /// <summary>Whether the bootstrap runs. Off by default; set it on the first start of an installation (the development settings of the templates turn it on).</summary>
    public bool Enabled { get; set; }

    /// <summary>The id of the tenant, when a deployment must keep a fixed one; a new UUIDv7 otherwise.</summary>
    public Guid? Id { get; set; }

    /// <summary>The slug of the tenant.</summary>
    public string Slug { get; set; } = string.Empty;

    /// <summary>The display name of the tenant.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The e-mail address of its first administrator, who is invited when the tenant is created; required when the table is empty unless <see cref="RequireAdministrator"/> is false.</summary>
    public string? AdministratorEmail { get; set; }

    /// <summary>
    /// Whether the first tenant needs an administrator address. True by default: with the identity module the first run needs an account to sign in with, and a tenant that nobody can administer is a mistake worth stopping for.
    /// Set it false for an application that does not use the identity module and signs people in itself: the tenant is then created with no invitation (an address, when given, is still used).
    /// </summary>
    public bool RequireAdministrator { get; set; } = true;
}

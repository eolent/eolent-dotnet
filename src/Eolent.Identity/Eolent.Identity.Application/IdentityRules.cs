using System;
using System.Collections.Generic;
using System.Linq;
using FluentValidation;

namespace Eolent.Identity.Application;

/// <summary>What a client sends to invite a user.</summary>
/// <param name="Email">The e-mail address the person signs in with at the identity provider.</param>
/// <param name="DisplayName">A display name, or null.</param>
/// <param name="RoleIds">Roles to assign at once, or null.</param>
public sealed record InviteUser(string Email, string? DisplayName = null, IReadOnlyList<Guid>? RoleIds = null);

/// <summary>What a client may send to reset a user's sign-in (the body is optional).</summary>
/// <param name="Email">The user's new e-mail address, or null to keep the one the user has. Giving one needs the permission <c>Identity.Users.ResetSignIn.NewAddress</c>.</param>
public sealed record ResetSignIn(string? Email = null);

/// <summary>What a client sends to register a host operator: the identifiers the identity provider sends for the person.</summary>
/// <param name="Issuer">The issuer of the operator's tokens.</param>
/// <param name="Subject">The operator's subject at the identity provider.</param>
/// <param name="DisplayName">A display name, or null.</param>
public sealed record CreateHostOperator(string Issuer, string Subject, string? DisplayName = null);

/// <summary>What a client sends to invite the administrator of a tenant.</summary>
/// <param name="Email">The address the person signs in with at the identity provider.</param>
public sealed record InviteAdministrator(string Email);

/// <summary>What a client sends to change a user: a JSON Merge Patch, so an absent property is left alone.</summary>
public sealed class UpdateUser
{
    /// <summary>The new display name, or null to leave it alone (an empty text clears it).</summary>
    public string? DisplayName { get; init; }
}

/// <summary>What a client sends to create a role.</summary>
/// <param name="Name">The name, unique in the tenant (case does not matter).</param>
/// <param name="Description">What it is for, or null.</param>
public sealed record CreateRole(string Name, string? Description = null);

/// <summary>What a client sends to change a role: a JSON Merge Patch.</summary>
public sealed class UpdateRole
{
    /// <summary>The new name, or null to leave it alone.</summary>
    public string? Name { get; init; }

    /// <summary>The new description, or null to leave it alone (an empty text clears it).</summary>
    public string? Description { get; init; }
}

/// <summary>What a client sends to grant permissions to a role: single permissions (a client expands a group into them).</summary>
/// <param name="Permissions">The permission names.</param>
public sealed record GrantPermissions(IReadOnlyList<string> Permissions);

/// <summary>The limits of the module's text fields.</summary>
public static class IdentityLimits
{
    /// <summary>The longest e-mail address (RFC 5321).</summary>
    public const int EmailLength = 254;

    /// <summary>The longest issuer of a token that is stored (the column is 500; a placeholder address is made of the subject, so the subject is shorter).</summary>
    public const int IssuerLength = 500;

    /// <summary>The longest subject of a token that is stored.</summary>
    public const int SubjectLength = 200;

    /// <summary>The longest display name.</summary>
    public const int DisplayNameLength = 200;

    /// <summary>The longest role name.</summary>
    public const int RoleNameLength = 100;

    /// <summary>The longest role description.</summary>
    public const int DescriptionLength = 500;

    /// <summary>The most permissions in one grant request.</summary>
    public const int MaxGrantsPerRequest = 200;

    /// <summary>The name of the built-in administrator role of every tenant; no other role may take it.</summary>
    public const string AdministratorRoleName = "Tenant administrator";

    /// <summary>The name of the built-in Everyone role of every tenant (hub ADR 0038); no other role may take it.</summary>
    public const string EveryoneRoleName = "Everyone";
}

/// <summary>The rules of an invitation.</summary>
public sealed class InviteUserValidator : AbstractValidator<InviteUser>
{
    /// <summary>Creates the validator.</summary>
    public InviteUserValidator()
    {
        RuleFor(static e => e.Email).NotEmpty().MaximumLength(IdentityLimits.EmailLength).EmailAddress();
        RuleFor(static e => e.DisplayName!).MaximumLength(IdentityLimits.DisplayNameLength).When(static e => e.DisplayName is not null);
        RuleFor(static e => e.RoleIds!).Must(static ids => ids.Count <= 50).When(static e => e.RoleIds is not null);
    }
}

/// <summary>The rules of a new host operator.</summary>
public sealed class CreateHostOperatorValidator : AbstractValidator<CreateHostOperator>
{
    /// <summary>Creates the validator.</summary>
    public CreateHostOperatorValidator()
    {
        RuleFor(static e => e.Issuer).NotEmpty().MaximumLength(500);
        RuleFor(static e => e.Subject).NotEmpty().MaximumLength(500);
        RuleFor(static e => e.DisplayName!).MaximumLength(IdentityLimits.DisplayNameLength).When(static e => e.DisplayName is not null);
    }
}

/// <summary>The rules of an administrator invitation by a host operator.</summary>
public sealed class InviteAdministratorValidator : AbstractValidator<InviteAdministrator>
{
    /// <summary>Creates the validator.</summary>
    public InviteAdministratorValidator()
    {
        RuleFor(static e => e.Email).NotEmpty().MaximumLength(IdentityLimits.EmailLength).EmailAddress();
    }
}

/// <summary>The rules of a change of a user.</summary>
public sealed class UpdateUserValidator : AbstractValidator<UpdateUser>
{
    /// <summary>Creates the validator.</summary>
    public UpdateUserValidator()
    {
        RuleFor(static e => e.DisplayName!).MaximumLength(IdentityLimits.DisplayNameLength).When(static e => e.DisplayName is not null);
    }
}

/// <summary>The rules of a new role.</summary>
public sealed class CreateRoleValidator : AbstractValidator<CreateRole>
{
    /// <summary>Creates the validator.</summary>
    public CreateRoleValidator()
    {
        RuleFor(static e => e.Name).NotEmpty().MaximumLength(IdentityLimits.RoleNameLength);
        RuleFor(static e => e.Description!).MaximumLength(IdentityLimits.DescriptionLength).When(static e => e.Description is not null);
    }
}

/// <summary>The rules of a change of a role.</summary>
public sealed class UpdateRoleValidator : AbstractValidator<UpdateRole>
{
    /// <summary>Creates the validator.</summary>
    public UpdateRoleValidator()
    {
        RuleFor(static e => e.Name!).NotEmpty().MaximumLength(IdentityLimits.RoleNameLength).When(static e => e.Name is not null);
        RuleFor(static e => e.Description!).MaximumLength(IdentityLimits.DescriptionLength).When(static e => e.Description is not null);
    }
}

/// <summary>The rules of a grant request.</summary>
public sealed class GrantPermissionsValidator : AbstractValidator<GrantPermissions>
{
    /// <summary>Creates the validator.</summary>
    public GrantPermissionsValidator()
    {
        RuleFor(static e => e.Permissions).NotNull().Must(static p => p is { Count: > 0 and <= IdentityLimits.MaxGrantsPerRequest });
        RuleForEach(static e => e.Permissions).NotEmpty().MaximumLength(200);
    }
}

/// <summary>Settings of the module (configuration section <c>Identity</c>).</summary>
public sealed class IdentityOptions
{
    /// <summary>Issuers of tokens whose <c>sub</c> already is the Eolent principal id (the test token issuer, the conformance tokens). For tests, samples and conformance runs only: a Production host refuses to start with one.</summary>
    public IList<IssuerOptions> Issuers { get; } = [];

    /// <summary>The development seed: principals and their grants, registered at startup. A Production host refuses to start with it enabled.</summary>
    public SeedOptions Seed { get; set; } = new();

    /// <summary>
    /// Whether a person who signs in with a valid token of a tenant and has no invitation gets a user with no role (off by default). With it off, only invited people can sign in. The development settings of the
    /// templates turn it on.
    /// </summary>
    public bool AutoProvision { get; set; }

    /// <summary>The most principals auto-provisioning creates per tenant per minute, counted in memory by each instance; beyond it a person without a principal is refused.</summary>
    public int AutoProvisionLimitPerMinute { get; set; } = 60;

    /// <summary>How long an instance remembers which principal a token's issuer and subject belong to (default 30 seconds, 0 to 60): another instance sees a disabled principal within this time.</summary>
    public TimeSpan PrincipalCacheDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How rarely the time of the last sign-in of a principal is written (default one hour).</summary>
    public TimeSpan LastSeenInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The first host operators of a new installation (like <c>createsuperuser</c>); see <see cref="BootstrapOptions"/>.</summary>
    public BootstrapOptions Bootstrap { get; set; } = new();

    /// <summary>The names of the claims the module reads from a token of the identity provider.</summary>
    public ClaimNames Claims { get; set; } = new();

    /// <summary>Assignments from groups; see <see cref="GroupRoleOptions"/>.</summary>
    public GroupRoleOptions GroupRoles { get; set; } = new();

    /// <summary>Grants from an external source; see <see cref="ExternalGrantOptions"/>.</summary>
    public ExternalGrantOptions ExternalGrants { get; set; } = new();

    /// <summary>The issuer the people are bound to now, while a deployment moves to another one (hub ADR 0037). Off while empty.</summary>
    public FormerIssuerOptions FormerIssuer { get; set; } = new();

    /// <summary>The problems with these settings in the environment <paramref name="isProduction"/> of a multi deployment; empty when they are valid.</summary>
    public IReadOnlyList<string> Problems(bool isProduction) => Problems(isProduction, singleTenant: false);

    /// <summary>
    /// The problems with these settings in the environment <paramref name="isProduction"/>; empty when they are valid. A single deployment (hub ADR 0017) has no host operators, so their bootstrap and their
    /// roles from groups are refused there; a multi deployment gets its first tenant administrators from the tenants module, so <c>Bootstrap:TenantAdministrators</c> is refused there.
    /// </summary>
    public IReadOnlyList<string> Problems(bool isProduction, bool singleTenant)
    {
        var problems = new List<string>();
        if (singleTenant && Bootstrap.ConfiguredOperators().Count > 0)
        {
            problems.Add("Identity:Bootstrap:HostOperators belongs to a multi deployment: a single deployment has no host operators. Name its first administrators under Identity:Bootstrap:TenantAdministrators.");
        }

        if (singleTenant && GroupRoles.HostRoles.Count > 0)
        {
            problems.Add("Identity:GroupRoles:HostRoles belongs to a multi deployment: a single deployment has no host operators.");
        }

        if (!singleTenant && Bootstrap.ConfiguredAdministrators().Count > 0)
        {
            problems.Add("Identity:Bootstrap:TenantAdministrators belongs to a single deployment: in a multi deployment a tenant's first administrator comes with the tenant (the tenants module).");
        }

        foreach (var address in Bootstrap.ConfiguredAdministrators())
        {
            if (!address.Contains('@', StringComparison.Ordinal) || address.Length > 254)
            {
                problems.Add($"Identity:Bootstrap:TenantAdministrators: \"{address}\" is not an e-mail address.");
            }
        }

        if (isProduction && Seed.Enabled)
        {
            problems.Add("Identity:Seed:Enabled must not be true in the Production environment: the seed registers principals with grants and is for development and tests only.");
        }

        if (isProduction && Issuers.Count > 0)
        {
            problems.Add("Identity:Issuers (tokens whose subject is the principal id) must not be configured in the Production environment: it is for tests, samples and conformance runs only.");
        }

        if (AutoProvisionLimitPerMinute < 1)
        {
            problems.Add("Identity:AutoProvisionLimitPerMinute must be at least 1.");
        }

        if (PrincipalCacheDuration < TimeSpan.Zero || PrincipalCacheDuration > TimeSpan.FromSeconds(60))
        {
            problems.Add("Identity:PrincipalCacheDuration must be between 0 and 60 seconds: a disabled user must be locked out within 60 seconds.");
        }

        if (GroupRoles.Enabled && (GroupRoles.MaxTokenLifetime < TimeSpan.FromSeconds(1) || GroupRoles.MaxTokenLifetime > TimeSpan.FromSeconds(60)))
        {
            problems.Add("Identity:GroupRoles:MaxTokenLifetime must be between 1 and 60 seconds (hub spec/tokens.md): a group removal must take effect within 60 seconds.");
        }

        if (GroupRoles.TenantRoles.Any(static pair => string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value)))
        {
            problems.Add("Identity:GroupRoles:TenantRoles: a group and a role name are not empty.");
        }

        if (GroupRoles.HostRoles.Any(static pair => string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value)))
        {
            problems.Add("Identity:GroupRoles:HostRoles: a group and a role name are not empty.");
        }

        foreach (var issuer in Issuers)
        {
            if (string.IsNullOrWhiteSpace(issuer.Issuer))
            {
                problems.Add("Identity:Issuers: every issuer needs its Issuer value.");
            }
        }

        foreach (var operatorEntry in Bootstrap.ConfiguredOperators())
        {
            if (string.IsNullOrWhiteSpace(operatorEntry.Issuer) || string.IsNullOrWhiteSpace(operatorEntry.Subject))
            {
                problems.Add("Identity:Bootstrap:HostOperators: every operator needs Issuer and Subject.");
            }
        }

        var duplicate = Bootstrap.ConfiguredOperators().Where(static o => !string.IsNullOrWhiteSpace(o.Issuer) && !string.IsNullOrWhiteSpace(o.Subject))
            .GroupBy(static o => (o.Issuer.Trim(), o.Subject.Trim())).FirstOrDefault(static g => g.Count() > 1);
        if (duplicate is not null)
        {
            problems.Add($"Identity:Bootstrap:HostOperators: the operator with Issuer \"{duplicate.Key.Item1}\" and Subject \"{duplicate.Key.Item2}\" is listed more than once.");
        }

        foreach (var principal in Seed.Principals)
        {
            if (principal.TenantId == Guid.Empty || principal.PrincipalId == Guid.Empty || string.IsNullOrWhiteSpace(principal.Email))
            {
                problems.Add("Identity:Seed:Principals: every principal needs TenantId, PrincipalId and Email.");
            }
        }

        return problems;
    }
}

/// <summary>The first host operators of a new installation. They are created at startup, with the built-in host administrator role, only while no host operator exists.</summary>
public sealed class BootstrapOptions
{
    /// <summary>The operators, by the issuer and subject the identity provider sends for them.</summary>
    public IList<BootstrapOperator> HostOperators { get; } = [];

    /// <summary>
    /// The operators that are really configured: an entry whose issuer, subject and display name are all empty is left out. Configuration from environment variables (a compose file that always names <c>HostOperators__0__Issuer</c>, empty when the
    /// operator is not set up yet) produces exactly such an entry, and it means "none".
    /// </summary>
    public IReadOnlyList<BootstrapOperator> ConfiguredOperators()
        => [.. HostOperators.Where(static o => !string.IsNullOrWhiteSpace(o.Issuer) || !string.IsNullOrWhiteSpace(o.Subject) || !string.IsNullOrWhiteSpace(o.DisplayName))];

    /// <summary>
    /// The first administrators of the built-in tenant of a single deployment (hub ADR 0017), by e-mail address. Each is invited with the administrator role at startup unless a principal with that address
    /// exists already, so a restart never gives the role back to someone who lost it. Like the first administrator of a tenant a host operator creates, they are exempt from the rule that a grantor gives only
    /// what they hold (hub ADR 0011): nobody gives them the role, the deployment's configuration does.
    /// </summary>
    public IList<string> TenantAdministrators { get; } = [];

    /// <summary>The addresses that are really configured, trimmed and without empty entries (an environment variable that is always named but empty means "none").</summary>
    public IReadOnlyList<string> ConfiguredAdministrators()
        => [.. TenantAdministrators.Where(static a => !string.IsNullOrWhiteSpace(a)).Select(static a => a.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)];
}

/// <summary>A host operator of the bootstrap.</summary>
public sealed class BootstrapOperator
{
    /// <summary>The issuer of the operator's tokens.</summary>
    public string Issuer { get; set; } = string.Empty;

    /// <summary>The operator's subject at the identity provider.</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>A display name, or null.</summary>
    public string? DisplayName { get; set; }
}

/// <summary>The names of the claims of a token of the identity provider. The defaults are the standard ones and <c>tenant_id</c>.</summary>
public sealed class ClaimNames
{
    /// <summary>The issuer.</summary>
    public string Issuer { get; set; } = "iss";

    /// <summary>The subject: the provider's own id of the person.</summary>
    public string Subject { get; set; } = "sub";

    /// <summary>The tenant a person belongs to (a UUID); the provider must set it.</summary>
    public string Tenant { get; set; } = "tenant_id";

    /// <summary>The e-mail address.</summary>
    public string Email { get; set; } = "email";

    /// <summary>Whether the provider verified the address (<c>true</c>).</summary>
    public string EmailVerified { get; set; } = "email_verified";

    /// <summary>The display name.</summary>
    public string Name { get; set; } = "name";

    /// <summary>The groups the company puts the person in (hub <c>spec/tokens.md</c>): an array of strings, read only while <see cref="IdentityOptions.GroupRoles"/> is on.</summary>
    public string Groups { get; set; } = "groups";
}

/// <summary>
/// Assignments from groups (hub <c>spec/permissions.md</c> section 2, ADR 0016): which tenant role each group of a token's groups claim calls for, by role name, or
/// <see cref="Administrator"/> for the tenant's built-in administrator role. One list for the deployment; the tenant is the token's. Off while the list is empty.
/// </summary>
public sealed class GroupRoleOptions
{
    /// <summary>The mapping value that names the built-in administrator role.</summary>
    public const string Administrator = "@administrator";

    /// <summary>Group name to tenant role name.</summary>
    public IDictionary<string, string> TenantRoles { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Group name to host role name (or <see cref="Administrator"/> for the host administrator role), for the tokens of host operators only: a tenant user's token never gives a host role.</summary>
    public IDictionary<string, string> HostRoles { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>While group roles are on, a token with a groups claim needs an <c>iat</c> and may live at most this long (1 to 60 seconds, default 60), or it is refused.</summary>
    public TimeSpan MaxTokenLifetime { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Whether assignments from groups are on, for tenant roles or host roles.</summary>
    public bool Enabled => TenantRoles.Count > 0 || HostRoles.Count > 0;

    /// <summary>The tenant role names <paramref name="groups"/> call for, sorted and without duplicates.</summary>
    public IReadOnlyList<string> TenantRolesFor(IEnumerable<string> groups)
        => RolesFor(TenantRoles, groups);

    /// <summary>The host role names <paramref name="groups"/> call for, sorted and without duplicates.</summary>
    public IReadOnlyList<string> HostRolesFor(IEnumerable<string> groups) => RolesFor(HostRoles, groups);

    private static List<string> RolesFor(IDictionary<string, string> mapping, IEnumerable<string> groups)
        => [.. groups.Select(g => mapping.TryGetValue(g, out var role) ? role : null).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
}

/// <summary>
/// Grants from an external source (hub <c>spec/permissions.md</c> section 2, ADR 0016): the ordinary permissions of users and host operators come from the company's permission service, asked one check at
/// a time (<see cref="CheckUri"/>) for the checks of <see cref="Mapping"/>. Who is an administrator stays the identity module's, and so do the explicit grants of agents. Off while <see cref="CheckUri"/>
/// is empty; when on, the operations that change roles, their grants or role assignments answer <c>409 Eolent.ExternallyManaged</c>.
/// </summary>
public sealed class ExternalGrantOptions
{
    /// <summary>
    /// The URI of one check, asked with GET; <c>{issuer}</c>, <c>{subject}</c>, <c>{tenant}</c> (empty for a host operator), <c>{resource}</c> and <c>{verb}</c> are replaced, escaped. Only a 2xx answer
    /// whose <see cref="AllowedPointer"/> is a JSON boolean counts; anything else makes the check fail with <c>503</c>.
    /// </summary>
    public string? CheckUri { get; set; }

    /// <summary>Where the answer says whether the check passed, as a JSON Pointer (default <c>/allowed</c>).</summary>
    public string AllowedPointer { get; set; } = "/allowed";

    /// <summary>How long one check may take (default 5 seconds).</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>What holding each check means in Eolent permissions.</summary>
    public IList<ExternalGrantMapping> Mapping { get; } = [];

    /// <summary>Whether grants come from the external source.</summary>
    public bool Enabled => !string.IsNullOrWhiteSpace(CheckUri);
}

/// <summary>One row of <see cref="ExternalGrantOptions.Mapping"/>: passing the check (<see cref="Resource"/>, <see cref="Verb"/>) grants <see cref="Grants"/>, for tenant users or host operators.</summary>
public sealed class ExternalGrantMapping
{
    /// <summary>The resource the permission service is asked about.</summary>
    public string Resource { get; set; } = string.Empty;

    /// <summary>The verb the permission service is asked about.</summary>
    public string Verb { get; set; } = string.Empty;

    /// <summary>The Eolent permissions a passed check grants; each declared by an installed module with the scope of the row.</summary>
    public IList<string> Grants { get; } = [];

    /// <summary><c>tenant</c> (the default) or <c>host</c>.</summary>
    public string Scope { get; set; } = "tenant";

    /// <summary>Whether the row is about host operators.</summary>
    public bool IsHost => string.Equals(Scope, "host", StringComparison.OrdinalIgnoreCase);
}

/// <summary>An issuer whose token subject is the Eolent principal id.</summary>
public sealed class IssuerOptions
{
    /// <summary>The <c>iss</c> value of its tokens.</summary>
    public string Issuer { get; set; } = string.Empty;

    /// <summary>Whether <c>sub</c> is the principal id as it is.</summary>
    public bool SubjectIsPrincipalId { get; set; } = true;
}

/// <summary>The development seed.</summary>
public sealed class SeedOptions
{
    /// <summary>Whether the seed runs.</summary>
    public bool Enabled { get; set; }

    /// <summary>The principals.</summary>
    public IList<SeedPrincipal> Principals { get; } = [];
}

/// <summary>A principal of the development seed.</summary>
public sealed class SeedPrincipal
{
    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The principal id (the <c>sub</c> of its tokens).</summary>
    public Guid PrincipalId { get; set; }

    /// <summary>The e-mail address.</summary>
    public string Email { get; set; } = string.Empty;

    /// <summary>The display name, when the principal is to have one.</summary>
    public string? DisplayName { get; set; }

    /// <summary>Whether the principal is a tenant administrator.</summary>
    public bool Administrator { get; set; }

    /// <summary>Whether the principal is seeded as a disabled user (a test person whose token still verifies, for a conformance run).</summary>
    public bool Disabled { get; set; }

    /// <summary>The permissions of its own role, for a principal that is not an administrator.</summary>
    public IList<string> Permissions { get; } = [];
}


/// <summary>
/// The former issuer of a change of identity provider (hub ADR 0037, <c>spec/tokens.md</c> section 5b): a user bound to exactly this issuer is moved to the token's issuer and subject at their own first sign-in,
/// until <see cref="Until"/>. Configuration only: never set through the API.
/// </summary>
public sealed class FormerIssuerOptions
{
    /// <summary>The most days ahead <see cref="Until"/> may be.</summary>
    public const int MaxDaysAhead = 90;

    /// <summary>The exact <c>iss</c> string the people are bound to now (compared character by character, a trailing slash included).</summary>
    public string? Issuer { get; set; }

    /// <summary>Until when people may move, a UTC time (a time without an offset is read as UTC). The rule is off from this moment on.</summary>
    public string? Until { get; set; }

    /// <summary>The addresses of the tenant administrators who may move (compared as invitations are: trimmed, lower case).</summary>
    public IList<string> Administrators { get; } = [];

    /// <summary>Whether either of the two settings that switch the rule on is given.</summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Issuer) || !string.IsNullOrWhiteSpace(Until);

    /// <summary><see cref="Until"/> as a UTC time, or null when it is absent or is not a time.</summary>
    public DateTimeOffset? UntilUtc
        => !string.IsNullOrWhiteSpace(Until)
            && DateTimeOffset.TryParse(Until.Trim(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;

    /// <summary>Whether the rule is on at <paramref name="now"/>: both settings are given and the time is before <see cref="Until"/>.</summary>
    public bool IsOn(DateTimeOffset now) => !string.IsNullOrWhiteSpace(Issuer) && UntilUtc is { } until && now < until;

    /// <summary>Whether <paramref name="issuer"/> is exactly the former issuer.</summary>
    public bool IsFormer(string? issuer) => !string.IsNullOrWhiteSpace(Issuer) && string.Equals(issuer, Issuer, StringComparison.Ordinal);

    /// <summary>The listed administrator addresses, normalised like an invitation's.</summary>
    public IReadOnlyList<string> ListedAdministrators() => [.. Administrators.Where(static a => !string.IsNullOrWhiteSpace(a)).Select(static a => a.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal)];

    /// <summary>Whether the (already normalised) address is listed.</summary>
    public bool IsListed(string normalizedEmail) => Administrators.Any(a => !string.IsNullOrWhiteSpace(a) && string.Equals(a.Trim().ToLowerInvariant(), normalizedEmail, StringComparison.Ordinal));

    /// <summary>The settings problems that make the host refuse to start, independent of the token authentication: the pair, the time, and the 90 days.</summary>
    public IReadOnlyList<string> Problems(DateTimeOffset now)
    {
        var problems = new List<string>();
        if (!IsConfigured)
        {
            return problems;
        }

        if (string.IsNullOrWhiteSpace(Issuer) || string.IsNullOrWhiteSpace(Until))
        {
            problems.Add("Identity:FormerIssuer:Issuer and Identity:FormerIssuer:Until are set together: one of them is missing.");
            return problems;
        }

        if (UntilUtc is not { } until)
        {
            problems.Add("Identity:FormerIssuer:Until is not a time (give it in UTC, for example 2027-02-01T00:00:00Z).");
        }
        else if (until > now.AddDays(MaxDaysAhead))
        {
            problems.Add($"Identity:FormerIssuer:Until is more than {MaxDaysAhead} days ahead: a rule that moves people is for a limited time.");
        }

        return problems;
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Application;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Testing;
using Eolent.Tenants.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Samples.Minimal;

/// <summary>
/// Everything that makes the sample runnable without an identity provider and none of it fit for production: the two tenants of the conformance fixtures (created through the tenants module), the grants of the fixture
/// principals, and the test tokens, which are written to the file named by <c>EOLENT_SAMPLE_TOKENS_FILE</c> as <c>NAME=token</c> lines for a conformance run.
/// </summary>
internal static class Development
{
    /// <summary>The tenant of the group tests whose only administrator comes from the administrators' group.</summary>
    public static readonly Guid TenantGamma = Guid.Parse("d3e5f7a9-2b4c-4d6e-8f0a-1b2c3d4e5f60");

    /// <summary>A user of tenant A who holds the readers' role by hand: the readers' group calls for the same role, its seed role <c>seed:hand-member@alpha.example</c>.</summary>
    public static readonly TestPrincipal HandMember = new("hand member", Guid.Parse("0192f000-0000-7000-8000-0000000000a2"), ConformanceFixture.TenantA);

    /// <summary>The six people of tenant A in the "own records" category (hub spec/record-access.md); their ids and token variables are the fixtures' <c>recordAccess.principals</c>.</summary>
    public static readonly IReadOnlyList<(string Variable, TestPrincipal Principal)> RecordAccessPrincipals =
    [
        ("EOLENT_TOKEN_RA_ADMIN", RecordAccessPrincipal("recordAccessAdmin", "c1")),
        ("EOLENT_TOKEN_RA_MEMBER1", RecordAccessPrincipal("recordAccessMember1", "c2")),
        ("EOLENT_TOKEN_RA_MEMBER2", RecordAccessPrincipal("recordAccessMember2", "c3")),
        ("EOLENT_TOKEN_RA_OUTSIDER", RecordAccessPrincipal("recordAccessOutsider", "c4")),
        ("EOLENT_TOKEN_RA_READER", RecordAccessPrincipal("recordAccessReader", "c5")),
        ("EOLENT_TOKEN_RA_AUDITOR", RecordAccessPrincipal("recordAccessAuditor", "c6")),
    ];

    /// <summary>The two people of tenant A in the "sign-in reset" category (hub spec/permissions.md, section 2): an administrator and a delegate who holds no role; the fixtures' <c>signInReset.principals</c>.</summary>
    public static readonly IReadOnlyList<(string Variable, TestPrincipal Principal)> SignInResetPrincipals =
    [
        ("EOLENT_TOKEN_SR_ADMIN", new TestPrincipal("signInResetAdmin", Guid.Parse("0192f000-0000-7000-8000-0000000000d1"), ConformanceFixture.TenantA)),
        ("EOLENT_TOKEN_SR_DELEGATE", new TestPrincipal("signInResetDelegate", Guid.Parse("0192f000-0000-7000-8000-0000000000d2"), ConformanceFixture.TenantA)),
    ];

    /// <summary>A user of tenant A who is disabled and whose token still verifies: the fixtures' <c>peopleLookup.principals.disabledMember</c> (hub category "People lookup").</summary>
    public static readonly (string Variable, TestPrincipal Principal) DisabledMember = ("EOLENT_TOKEN_PL_DISABLED", new TestPrincipal("disabledMember", Guid.Parse("0192f000-0000-7000-8000-0000000000f1"), ConformanceFixture.TenantA));

    /// <summary>The person of tenant A in the "warnings" category (hub spec/warnings.md) who may change deals and not confirm the name of another deal; the fixtures' <c>warnings.principals.noConfirm</c>.</summary>
    public static readonly (string Variable, TestPrincipal Principal) WarningsNoConfirm = ("EOLENT_TOKEN_WR_NOCONFIRM", new TestPrincipal("warningsNoConfirm", Guid.Parse("0192f000-0000-7000-8000-000000000401"), ConformanceFixture.TenantA));

    /// <summary>The two people of tenant A in the "import" category (hub spec/import.md): one may create contracts and not import them, one may import and not create; the fixtures' <c>import.principals</c>.</summary>
    public static readonly IReadOnlyList<(string Variable, TestPrincipal Principal)> ImportPrincipals =
    [
        ("EOLENT_TOKEN_IM_CREATOR", new TestPrincipal("importCreator", Guid.Parse("0192f000-0000-7000-8000-000000000101"), ConformanceFixture.TenantA)),
        ("EOLENT_TOKEN_IM_IMPORTER", new TestPrincipal("importImporter", Guid.Parse("0192f000-0000-7000-8000-000000000102"), ConformanceFixture.TenantA)),
    ];

    /// <summary>The three people of tenant A in the "soft delete" category (hub spec/soft-delete.md): one holds Restore, one Purge, one neither; the fixtures' <c>softDelete.principals</c>.</summary>
    public static readonly IReadOnlyList<(string Variable, TestPrincipal Principal)> SoftDeletePrincipals =
    [
        ("EOLENT_TOKEN_SD_RESTORER", new TestPrincipal("softDeleteRestorer", Guid.Parse("0192f000-0000-7000-8000-0000000000e1"), ConformanceFixture.TenantA)),
        ("EOLENT_TOKEN_SD_PURGER", new TestPrincipal("softDeletePurger", Guid.Parse("0192f000-0000-7000-8000-0000000000e2"), ConformanceFixture.TenantA)),
        ("EOLENT_TOKEN_SD_PLAIN", new TestPrincipal("softDeletePlain", Guid.Parse("0192f000-0000-7000-8000-0000000000e3"), ConformanceFixture.TenantA)),
    ];

    /// <summary>The people of tenant A in the "lines" category (hub spec/lines.md): one only reads orders, one holds nothing of sales, two keep visits of their own, one reads the audit log without ReadAll; the fixtures' <c>lines.principals</c> and <c>lines.owned.principals</c>.</summary>
    public static readonly IReadOnlyList<(string Variable, TestPrincipal Principal)> LinesPrincipals =
    [
        ("EOLENT_TOKEN_LN_READER", new TestPrincipal("linesReader", Guid.Parse("0192f000-0000-7000-8000-000000000201"), ConformanceFixture.TenantA)),
        ("EOLENT_TOKEN_LN_NONE", new TestPrincipal("linesNone", Guid.Parse("0192f000-0000-7000-8000-000000000202"), ConformanceFixture.TenantA)),
        ("EOLENT_TOKEN_LN_OWNER", new TestPrincipal("linesOwner", Guid.Parse("0192f000-0000-7000-8000-000000000203"), ConformanceFixture.TenantA)),
        ("EOLENT_TOKEN_LN_OTHER", new TestPrincipal("linesOther", Guid.Parse("0192f000-0000-7000-8000-000000000204"), ConformanceFixture.TenantA)),
        ("EOLENT_TOKEN_LN_AUDITOR", new TestPrincipal("linesAuditor", Guid.Parse("0192f000-0000-7000-8000-000000000205"), ConformanceFixture.TenantA)),
    ];

    public static readonly IReadOnlyList<(string Variable, TestPrincipal Principal)> HistoryPrincipals =
    [
        ("EOLENT_TOKEN_HS_READER", new TestPrincipal("historyReader", Guid.Parse("0192f000-0000-7000-8000-000000000301"), ConformanceFixture.TenantA)),
        ("EOLENT_TOKEN_HS_NOHISTORY", new TestPrincipal("historyNoHistory", Guid.Parse("0192f000-0000-7000-8000-000000000302"), ConformanceFixture.TenantA)),
        ("EOLENT_TOKEN_HS_NOREAD", new TestPrincipal("historyNoRead", Guid.Parse("0192f000-0000-7000-8000-000000000303"), ConformanceFixture.TenantA)),
        ("EOLENT_TOKEN_HS_NONAMES", new TestPrincipal("historyNoNames", Guid.Parse("0192f000-0000-7000-8000-000000000304"), ConformanceFixture.TenantA, ConformanceFixture.UserA.Subject)),
        ("EOLENT_TOKEN_HS_NOREFERENCE", new TestPrincipal("historyNoReference", Guid.Parse("0192f000-0000-7000-8000-000000000305"), ConformanceFixture.TenantA)),
        ("EOLENT_TOKEN_HS_OWNER", new TestPrincipal("historyOwner", Guid.Parse("0192f000-0000-7000-8000-000000000306"), ConformanceFixture.TenantA)),
        ("EOLENT_TOKEN_HS_OTHER", new TestPrincipal("historyOther", Guid.Parse("0192f000-0000-7000-8000-000000000307"), ConformanceFixture.TenantA)),
    ];

    /// <summary>The people of tenant A in the "many rows" category (hub spec/many-rows.md): three each lack one kind of permission on notes, and three keep tickets of their own, one of them with ReadAll; the fixtures' <c>bulk.principals</c> and <c>bulk.owned.principals</c>.</summary>
    public static readonly IReadOnlyList<(string Variable, TestPrincipal Principal)> BulkPrincipals =
    [
        ("EOLENT_TOKEN_BK_NOMANY", new TestPrincipal("bulkNoMany", Guid.Parse("0192f000-0000-7000-8000-000000000401"), ConformanceFixture.TenantA)),
        ("EOLENT_TOKEN_BK_NOSINGLE", new TestPrincipal("bulkNoSingle", Guid.Parse("0192f000-0000-7000-8000-000000000402"), ConformanceFixture.TenantA)),
        ("EOLENT_TOKEN_BK_NORESTORE", new TestPrincipal("bulkNoRestore", Guid.Parse("0192f000-0000-7000-8000-000000000403"), ConformanceFixture.TenantA)),
        ("EOLENT_TOKEN_BK_OWNER", new TestPrincipal("bulkOwner", Guid.Parse("0192f000-0000-7000-8000-000000000404"), ConformanceFixture.TenantA)),
        ("EOLENT_TOKEN_BK_OTHER", new TestPrincipal("bulkOther", Guid.Parse("0192f000-0000-7000-8000-000000000405"), ConformanceFixture.TenantA)),
        ("EOLENT_TOKEN_BK_AUDITOR", new TestPrincipal("bulkAuditor", Guid.Parse("0192f000-0000-7000-8000-000000000406"), ConformanceFixture.TenantA)),
    ];

    private static TestPrincipal RecordAccessPrincipal(string name, string suffix) => new(name, Guid.Parse("0192f000-0000-7000-8000-0000000000" + suffix), ConformanceFixture.TenantA);

    /// <summary>
    /// Makes sure the two tenants of the conformance fixtures exist (alpha and beta, with the ids the fixtures name), through the same use case as the API. Call it after the schema exists. It is idempotent.
    /// </summary>
    public static async Task EnsureTenantsAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var provisioner = scope.ServiceProvider.GetRequiredService<TenantProvisioner>();
        await provisioner.EnsureAsync(ConformanceFixture.TenantA, "alpha", "Alpha", null, CancellationToken.None);
        await using var second = services.CreateAsyncScope();
        await second.ServiceProvider.GetRequiredService<TenantProvisioner>().EnsureAsync(ConformanceFixture.TenantB, "beta", "Beta", null, CancellationToken.None);
        await using var third = services.CreateAsyncScope();
        await third.ServiceProvider.GetRequiredService<TenantProvisioner>().EnsureAsync(TenantGamma, "gamma", "Gamma", null, CancellationToken.None);
    }

    /// <summary>
    /// What each fixture principal may do (spec/permissions.md): the users of the tenants hold the widgets and the audit log, the limited user nothing, the agent only reads widgets. The tenant principals are registered
    /// in the identity module by its development seed (<see cref="IdentitySettings"/>); a host principal is not registered there, so its grants stay here: it may switch tenants only when its name says so.
    /// </summary>
    public static InMemoryGrantStore HostGrants(bool bench)
    {
        var store = new InMemoryGrantStore();
        string[] switching = ["Tenants.Tenants", "Tenants.Tenants.Switch", "Widgets.Widgets", "Widgets.Widgets.Read", "Audit.AuditLogs", "Audit.AuditLogs.Read"];

        // The bench: what the tenants screens of the kit need, as the ERP sample's host operator holds it.
        if (bench)
        {
            switching = [.. switching, "Tenants.Tenants.Read", "Tenants.Tenants.Create", "Tenants.Tenants.Update", "Tenants.Tenants.Suspend", "Identity.TenantAdministrators", "Identity.TenantAdministrators.Invite"];
        }

        store.Set(ConformanceFixture.HostSwitch.Subject, null, false, switching);
        store.Set(ConformanceFixture.Host.Subject, null, false, "Jobs.HostRuns.Read", "Widgets.HostJobs.Run", "Settings.HostSettings.Read", "Settings.HostSettings.Manage", "Webhooks.HostSubscriptions.Manage", "Tenants.Tenants.Read", "Identity.GroupMapping.Read");
        return store;
    }

    /// <summary>The largest file of the conformance run (<c>EOLENT_FILES_MAX_BYTES</c>, the <c>maxBytes</c> of the fixtures): the suite sends a file of exactly that size and one byte more.</summary>
    public static async Task SeedFileLimitAsync(IServiceProvider services, IConfiguration configuration)
    {
        if (long.TryParse(configuration["EOLENT_FILES_MAX_BYTES"], System.Globalization.CultureInfo.InvariantCulture, out var limit))
        {
            await using var scope = services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ISettings>().SetAsync(FileSettings.MaxBytes, SettingLevel.Global, limit);
        }
    }

    /// <summary>The longest side of a published picture from <c>EOLENT_FILES_PUBLIC_MAX_SIDE</c>; the suite's "public images" fixtures name it.</summary>
    public static async Task SeedPublicImageSideAsync(IServiceProvider services, IConfiguration configuration)
    {
        if (long.TryParse(configuration["EOLENT_FILES_PUBLIC_MAX_SIDE"], System.Globalization.CultureInfo.InvariantCulture, out var side))
        {
            await using var scope = services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ISettings>().SetAsync(PublicImages.MaxSide, SettingLevel.Global, side);
        }
    }

    /// <summary>The grants of the host: tenant principals from the identity module (its own grants, or the external source's), the host principal of the fixtures from memory.</summary>
    internal sealed class FixtureGrants(IGrantStore tenants, InMemoryGrantStore host) : IGrantStore
    {
        public Task<Grants> GetGrantsAsync(Guid principalId, Guid? tenantId, CancellationToken cancellationToken)
            => tenantId is null ? host.GetGrantsAsync(principalId, tenantId, cancellationToken) : tenants.GetGrantsAsync(principalId, tenantId, cancellationToken);
    }

    /// <summary>
    /// The settings of the identity module for this host: the test token issuer passes as it is (its <c>sub</c> is the principal id) and the fixture principals of the tenants are seeded. For the suite's
    /// "groups" category the people of the sample's test identity provider (<see cref="ProviderTokens"/>) are auto-provisioned, and the suite's groups are mapped to the hand member's seed role and to the
    /// tenant administrator. With <paramref name="permissionService"/> (the external grants run, <c>EOLENT_SAMPLE_PERMISSION_SERVICE</c>) the grants come from the hub's conformance permission service at that
    /// address, and tenant A's user is the tenant administrator: administrators stay the identity module's, so it may call the role operations the suite expects 409 from.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> IdentitySettings(string? permissionService, bool bench)
    {
        var external = !string.IsNullOrEmpty(permissionService);
        // The soft delete category: tenants A and B hold everything of notes and stamps (Restore and Purge included); the three people of tenant A hold the ordinary permissions and, one each, Restore or Purge.
        string[] notesEverything = ["Notes.Notes", "Notes.Notes.Read", "Notes.Notes.Create", "Notes.Notes.Update", "Notes.Notes.Delete", "Notes.Notes.Restore", "Notes.Notes.Purge", "Notes.Notes.PublishImages", "Notes.Stamps", "Notes.Stamps.Read", "Notes.Stamps.Create", "Notes.Stamps.Delete",
            "Notes.Notes.DeleteMany", "Notes.Notes.ChangeMany", "Notes.Stamps.Update", "Notes.Stamps.DeleteMany", "Notes.Stamps.ChangeMany"];
        string[] notesOrdinary = ["Notes.Notes", "Notes.Notes.Read", "Notes.Notes.Create", "Notes.Notes.Update", "Notes.Notes.Delete"];
        string[] contracts = ["Contracts.Contracts", "Contracts.Contracts.Read", "Contracts.Contracts.Create", "Contracts.Contracts.Import", "Contracts.Partners", "Contracts.Partners.Create"];
        // The warnings category: tenants A and B hold everything of deals; one person of tenant A lacks the permission to confirm the name of another deal (the fixtures' warnings.principals.noConfirm).
        string[] dealsOrdinary = ["Deals.Deals", "Deals.Deals.Read", "Deals.Deals.Create", "Deals.Deals.Update", "Deals.Deals.Delete", "Deals.Deals.DeleteMany", "Deals.Deals.ChangeMany", "Deals.Deals.Import"];
        // The lines category: tenants A and B hold everything of sales (ReadAll and WriteAll of visits included).
        string[] salesEverything = ["Sales.Orders.Read", "Sales.Orders.Create", "Sales.Orders.Update", "Sales.Orders.Delete", "Sales.Orders.Restore", "Sales.Orders.Purge", "Sales.Quotes.Read", "Sales.Quotes.Create", "Sales.Quotes.Update", "Sales.Quotes.Delete", "Sales.Visits.Read", "Sales.Visits.Create", "Sales.Visits.Update", "Sales.Visits.Delete", "Sales.Visits.ReadAll", "Sales.Visits.WriteAll", "Sales.Orders.ReadHistory", "Sales.Quotes.ReadHistory", "Sales.Visits.ReadHistory"];
        string[] visits = ["Sales.Visits.Read", "Sales.Visits.Create", "Sales.Visits.Update", "Sales.Visits.Delete"];
        string[] everything = ["Widgets.Widgets", "Widgets.Widgets.Read", "Widgets.Widgets.Create", "Widgets.Widgets.Update", "Identity.Users.Invite", "Identity.Users.Read", "Identity.Users.Update", "Identity.Users.Disable", "Identity.Users.AssignRoles", "Identity.Roles.Read", "Identity.Roles.Create", "Identity.Roles.Update", "Identity.Roles.Delete", "Identity.Roles.Grant", "Audit.AuditLogs", "Audit.AuditLogs.Read", "Jobs.Runs.Read", "Jobs.Calendars.Manage", "Jobs.Schedules.Manage", "Widgets.Jobs.Run", "Settings.Settings", "Settings.Settings.Read", "Settings.Settings.Manage", "Webhooks.Subscriptions", "Webhooks.Subscriptions.Manage", .. notesEverything, .. contracts, .. salesEverything, .. dealsOrdinary, "Deals.Deals.ConfirmDuplicate"];
        // The own records category: the administrator holds every tenant permission (departments, ReadAll and WriteAll included); the members and the outsider use registers and tickets in their own scope; the reader
        // adds ReadAll but not WriteAll; the auditor belongs to no department, may create a register (to be refused for want of one) and reads the audit log without holding ReadAll.
        string[] own = ["Registers.Registers", "Registers.Registers.Read", "Registers.Registers.Create", "Registers.Registers.Update", "Registers.Tickets", "Registers.Tickets.Read", "Registers.Tickets.Create", "Registers.Tickets.Update"];
        string[] reads = [.. own, "Registers.Registers.ReadAll", "Registers.Tickets.ReadAll"];
        string[] auditing = ["Registers.Registers", "Registers.Registers.Read", "Registers.Registers.Create", "Audit.AuditLogs", "Audit.AuditLogs.Read"];
        // The many rows category (hub spec/many-rows.md).
        string[] Without(params string[] suffixes) => [.. notesEverything.Where(p => !suffixes.Any(s => p.EndsWith(s, StringComparison.Ordinal)))];
        string[] tickets = ["Registers.Tickets", "Registers.Tickets.Read", "Registers.Tickets.Create", "Registers.Tickets.Update", "Registers.Tickets.Delete", "Registers.Tickets.DeleteMany", "Registers.Tickets.ChangeMany"];
        var ra = RecordAccessPrincipals.Select(static p => p.Principal).ToArray();
        var settings = new Dictionary<string, string?>(IdentitySeedSettings.Build(
            (ra[0], "ra-admin@alpha.example", true, []),
            (ra[1], "ra-member1@alpha.example", false, own),
            (ra[2], "ra-member2@alpha.example", false, own),
            (ra[3], "ra-outsider@alpha.example", false, own),
            (ra[4], "ra-reader@alpha.example", false, reads),
            (ra[5], "ra-auditor@alpha.example", false, auditing),
            (WarningsNoConfirm.Principal, "wr-no-confirm@alpha.example", false, dealsOrdinary),
            (BulkPrincipals[0].Principal, "bk-nomany@alpha.example", false, Without(".DeleteMany", ".ChangeMany")),
            (BulkPrincipals[1].Principal, "bk-nosingle@alpha.example", false, Without(".Delete", ".Update")),
            (BulkPrincipals[2].Principal, "bk-norestore@alpha.example", false, Without(".Restore")),
            (BulkPrincipals[3].Principal, "bk-owner@alpha.example", false, tickets),
            (BulkPrincipals[4].Principal, "bk-other@alpha.example", false, tickets),
            (BulkPrincipals[5].Principal, "bk-auditor@alpha.example", false, [.. tickets, "Registers.Tickets.ReadAll"]),
            (ImportPrincipals[0].Principal, "im-creator@alpha.example", false, ["Contracts.Contracts.Create"]),
            (ImportPrincipals[1].Principal, "im-importer@alpha.example", false, ["Contracts.Contracts.Import"]),
            (SoftDeletePrincipals[0].Principal, "sd-restorer@alpha.example", false, [.. notesOrdinary, "Notes.Notes.Restore"]),
            (SoftDeletePrincipals[1].Principal, "sd-purger@alpha.example", false, [.. notesOrdinary, "Notes.Notes.Purge"]),
            (SoftDeletePrincipals[2].Principal, "sd-plain@alpha.example", false, notesOrdinary),
            (LinesPrincipals[0].Principal, "ln-reader@alpha.example", false, ["Sales.Orders.Read"]),
            (LinesPrincipals[1].Principal, "ln-none@alpha.example", false, []),
            (LinesPrincipals[2].Principal, "ln-owner@alpha.example", false, visits),
            (LinesPrincipals[3].Principal, "ln-other@alpha.example", false, visits),
            (LinesPrincipals[4].Principal, "ln-auditor@alpha.example", false, ["Audit.AuditLogs", "Audit.AuditLogs.Read"]),
            // The history category: none holds a permission of the audit log; the first five differ in one thing each, the last two hold visits in their own scope. Every person holds Identity.People.Read
            // through the Everyone role, so the one that may not see names is an agent, which holds only what it was granted.
            (HistoryPrincipals[0].Principal, "hs-reader@alpha.example", false, ["Sales.Orders.Read", "Sales.Orders.ReadHistory", "Widgets.Widgets.Read"]),
            (HistoryPrincipals[1].Principal, "hs-no-history@alpha.example", false, ["Sales.Orders.Read"]),
            (HistoryPrincipals[2].Principal, "hs-no-read@alpha.example", false, ["Sales.Orders.ReadHistory"]),
            (HistoryPrincipals[3].Principal, "hs-no-names@alpha.example", false, ["Sales.Orders.Read", "Sales.Orders.ReadHistory"]),
            (HistoryPrincipals[4].Principal, "hs-no-reference@alpha.example", false, ["Sales.Orders.Read", "Sales.Orders.ReadHistory"]),
            (HistoryPrincipals[5].Principal, "hs-owner@alpha.example", false, [.. visits, "Sales.Visits.ReadHistory"]),
            (HistoryPrincipals[6].Principal, "hs-other@alpha.example", false, [.. visits, "Sales.Visits.ReadHistory"]),
            // The sign-in reset category: the administrator has the tenant administrator role (so the new-address permission comes from the role), the delegate has no role at all; the suite gives the delegate roles of its own.
            (SignInResetPrincipals[0].Principal, "sr-admin@alpha.example", true, []),
            (SignInResetPrincipals[1].Principal, "sr-delegate@alpha.example", false, []),
            // On the bench the users of the tenants are administrators: they hold the users, roles and gadgets screens too.
            (ConformanceFixture.UserA, "user@alpha.example", external || bench, everything),
            (ConformanceFixture.UserB, "user@beta.example", bench, everything),
            (ConformanceFixture.UserALimited, "limited@alpha.example", false, []),
            // The agent also holds the ordinary permissions of notes: the soft delete category deletes a note with it (fixtures softDelete.agent) to see whose id deletedBy names.
            (ConformanceFixture.AgentA, "agent@alpha.example", false, ["Widgets.Widgets.Read", .. notesOrdinary]),
            (HandMember, "hand-member@alpha.example", false, ["Widgets.Widgets.Read"]),
            (DisabledMember.Principal, "disabled-member@alpha.example", false, [])), StringComparer.Ordinal)
        {
            ["Identity:AutoProvision"] = "true",
            ["Identity:GroupRoles:TenantRoles:conformance-readers"] = "seed:hand-member@alpha.example",
            ["Identity:GroupRoles:TenantRoles:conformance-admins"] = "@administrator",
        };
        // The history category names a person who did something: tenant A's user needs a display name (a name that holds "@" is an address and is not given).
        var named = settings.First(static pair => pair.Key.EndsWith(":PrincipalId", StringComparison.Ordinal) && pair.Value == ConformanceFixture.UserA.Subject.ToString()).Key;
        settings[named[..^"PrincipalId".Length] + "DisplayName"] = "Alpha User";
        // The disabled member is seeded as a disabled user (the seed has no other way to say it).
        var disabledKey = settings.First(static pair => pair.Key.EndsWith(":PrincipalId", StringComparison.Ordinal) && pair.Value == DisabledMember.Principal.Subject.ToString()).Key;
        settings[disabledKey[..^"PrincipalId".Length] + "Disabled"] = "true";
        if (external)
        {
            settings["Identity:ExternalGrants:CheckUri"] = permissionService!.TrimEnd('/') + "/check?subject={subject}&tenant={tenant}&resource={resource}&verb={verb}";
            settings["Identity:ExternalGrants:Mapping:0:Resource"] = "widgets";
            settings["Identity:ExternalGrants:Mapping:0:Verb"] = "create";
            settings["Identity:ExternalGrants:Mapping:0:Grants:0"] = "Widgets.Widgets.Create";
        }

        return settings;
    }

    /// <summary>
    /// Writes the tokens of the fixture principals as <c>NAME=token</c> lines when the environment asks for it, and <c>EOLENT_TOKEN_EXTERNAL</c>, the person of the external grants run, whose grants come from the
    /// permission service (an hour, no groups).
    /// </summary>
    public static void WriteTokens(TestTokenIssuer issuer, ProviderTokens provider)
    {
        var path = Environment.GetEnvironmentVariable("EOLENT_SAMPLE_TOKENS_FILE");
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        var external = provider.Issue(ProviderTokens.ExternalMember, ConformanceFixture.TenantA, null, TimeSpan.FromHours(1));
        File.WriteAllLines(path, issuer.ConformanceTokens().Select(static pair => $"{pair.Key}={pair.Value}")
            .Concat(RecordAccessPrincipals.Select(p => $"{p.Variable}={issuer.Issue(p.Principal)}"))
            .Concat(SoftDeletePrincipals.Select(p => $"{p.Variable}={issuer.Issue(p.Principal)}"))
            .Concat(BulkPrincipals.Select(p => $"{p.Variable}={issuer.Issue(p.Principal)}"))
            .Concat(LinesPrincipals.Select(p => $"{p.Variable}={issuer.Issue(p.Principal)}"))
            .Concat(HistoryPrincipals.Select(p => $"{p.Variable}={issuer.Issue(p.Principal)}"))
            .Concat(ImportPrincipals.Select(p => $"{p.Variable}={issuer.Issue(p.Principal)}"))
            .Append($"{WarningsNoConfirm.Variable}={issuer.Issue(WarningsNoConfirm.Principal)}")
            .Concat(SignInResetPrincipals.Select(p => $"{p.Variable}={issuer.Issue(p.Principal)}"))
            .Append($"{DisabledMember.Variable}={issuer.Issue(DisabledMember.Principal)}")
            .Append("EOLENT_TOKEN_EXTERNAL=" + external));
    }
}

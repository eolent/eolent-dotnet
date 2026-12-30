using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Api;
using Eolent.Identity.Application;
using Eolent.Identity.Domain;
using Eolent.Identity.Infrastructure;
using Eolent.Kernel.Data;
using Eolent.Kernel.Data.Contract;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Tenants.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eolent.Identity.DataContract;

/// <summary>
/// What the database itself enforces for the identity module, run on each real provider: the unique e-mail address and role name per tenant, the unique binding to the identity provider (two invited principals
/// never collide), the unique grant and assignment, tenant isolation, and the store's queries translating.
/// </summary>
public abstract class IdentityDataContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    /// <summary>Configures the provider for the database called <paramref name="database"/>, creating the database and its schema when the provider needs it.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private sealed class IdentityContext(DbContextOptions<IdentityContext> options, ITenantContext tenant, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, null, models);

    private IdentityContext Context(string database)
    {
        var builder = new DbContextOptionsBuilder<IdentityContext>();
        UseProvider(builder, database);
        return new IdentityContext(builder.Options, new AmbientTenantContext(), [new IdentityModel()]);
    }

    private static Principal NewPrincipal(string email, string? issuer = null, string? subject = null, PrincipalStatus status = PrincipalStatus.Invited)
    {
        var now = DateTimeOffset.UtcNow;
        return new Principal { Id = Guid.CreateVersion7(), Email = email, Issuer = issuer, Subject = subject, Status = status, CreatedAt = now, UpdatedAt = now };
    }

    private static Role NewRole(string name, bool administrator = false)
    {
        var now = DateTimeOffset.UtcNow;
        return new Role { Id = Guid.CreateVersion7(), Name = name, NormalizedName = name.ToLowerInvariant(), IsAdministrator = administrator, CreatedAt = now, UpdatedAt = now };
    }

    [Fact]
    public async Task Departments_are_found_by_name_among_the_ids_given_active_ones_of_the_tenant_only()
    {
        var database = Guid.NewGuid().ToString();
        var sales = NewDepartment("Sales", true);
        var support = NewDepartment("Support", true);
        var closed = NewDepartment("Closed", false);
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.AddRange(sales, support, closed);
            await db.SaveChangesAsync();
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            var departments = new EfDepartmentStore(db);
            var all = await departments.FindActiveAsync(["  SALES ", "support", "closed", "nobody"], null, default);
            Assert.Equal([(sales.Id, "sales"), (support.Id, "support")], all.OrderBy(static d => d.Name, StringComparer.Ordinal).Select(static d => (d.Id, d.Name)));
            var own = await departments.FindActiveAsync(["sales", "support"], [support.Id], default);
            Assert.Equal(support.Id, Assert.Single(own).Id);
            Assert.Empty(await departments.FindActiveAsync(["sales"], [], default));
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var db = Context(database);
            Assert.Empty(await new EfDepartmentStore(db).FindActiveAsync(["sales"], null, default));
        }
    }

    private static Department NewDepartment(string name, bool active)
    {
        var now = DateTimeOffset.UtcNow;
        return new Department { Id = Guid.CreateVersion7(), Name = name, NormalizedName = name.ToLowerInvariant(), IsActive = active, CreatedAt = now, UpdatedAt = now };
    }

    [Fact]
    public async Task An_email_address_is_unique_per_tenant_and_another_tenant_may_use_it()
    {
        var database = Guid.NewGuid().ToString();
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.Add(NewPrincipal("a@x.example"));
            await db.SaveChangesAsync();
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.Add(NewPrincipal("a@x.example"));
            await Rejects.SaveAsync(() => db.SaveChangesAsync());
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var db = Context(database);
            db.Add(NewPrincipal("a@x.example"));
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task The_binding_to_the_identity_provider_is_unique_per_tenant_once_it_exists_and_two_invited_principals_never_collide()
    {
        var database = Guid.NewGuid().ToString();
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.Add(NewPrincipal("one@x.example"));
            db.Add(NewPrincipal("two@x.example"));
            db.Add(NewPrincipal("bound@x.example", "https://idp", "42", PrincipalStatus.Active));
            await db.SaveChangesAsync();
        }

        // The same person in the same tenant is one principal; in another tenant it has a principal of its own.
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.Add(NewPrincipal("same-person@x.example", "https://idp", "42", PrincipalStatus.Active));
            await Rejects.SaveAsync(() => db.SaveChangesAsync());
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var db = Context(database);
            db.Add(NewPrincipal("same-person@y.example", "https://idp", "42", PrincipalStatus.Active));
            await db.SaveChangesAsync();
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.Add(NewPrincipal("three@x.example"));
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task A_role_name_is_unique_per_tenant_whatever_its_case_and_grants_and_assignments_are_unique()
    {
        var database = Guid.NewGuid().ToString();
        var role = NewRole("Sales");
        var principal = NewPrincipal("p@x.example");
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.Add(role);
            db.Add(principal);
            db.Add(new RoleGrant { Id = Guid.CreateVersion7(), RoleId = role.Id, Permission = "Identity.Users.Read", CreatedAt = DateTimeOffset.UtcNow });
            db.Add(new RoleAssignment { Id = Guid.CreateVersion7(), PrincipalId = principal.Id, RoleId = role.Id, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.Add(NewRole("SALES"));
            await Rejects.SaveAsync(() => db.SaveChangesAsync());
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.Add(new RoleGrant { Id = Guid.CreateVersion7(), RoleId = role.Id, Permission = "Identity.Users.Read", CreatedAt = DateTimeOffset.UtcNow });
            await Rejects.SaveAsync(() => db.SaveChangesAsync());
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.Add(new RoleAssignment { Id = Guid.CreateVersion7(), PrincipalId = principal.Id, RoleId = role.Id, CreatedAt = DateTimeOffset.UtcNow });
            await Rejects.SaveAsync(() => db.SaveChangesAsync());
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var db = Context(database);
            db.Add(NewRole("sales"));
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task The_effective_grants_are_the_roles_of_an_active_principal_and_nothing_for_an_invited_or_disabled_one_and_stay_in_the_tenant()
    {
        var database = Guid.NewGuid().ToString();
        var admin = NewRole("Tenant administrator", administrator: true);
        var sales = NewRole("Sales");
        var boss = NewPrincipal("boss@x.example", "https://idp", "1", PrincipalStatus.Active);
        var seller = NewPrincipal("seller@x.example", "https://idp", "2", PrincipalStatus.Active);
        var off = NewPrincipal("off@x.example", "https://idp", "3", PrincipalStatus.Disabled);
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.AddRange(admin, sales, boss, seller, off);
            db.Add(new RoleGrant { Id = Guid.CreateVersion7(), RoleId = sales.Id, Permission = "Identity.Users.Read", CreatedAt = DateTimeOffset.UtcNow });
            db.Add(new RoleGrant { Id = Guid.CreateVersion7(), RoleId = sales.Id, Permission = "Identity.Roles.Read", CreatedAt = DateTimeOffset.UtcNow });
            db.AddRange(
                new RoleAssignment { Id = Guid.CreateVersion7(), PrincipalId = boss.Id, RoleId = admin.Id, CreatedAt = DateTimeOffset.UtcNow },
                new RoleAssignment { Id = Guid.CreateVersion7(), PrincipalId = seller.Id, RoleId = sales.Id, CreatedAt = DateTimeOffset.UtcNow },
                new RoleAssignment { Id = Guid.CreateVersion7(), PrincipalId = off.Id, RoleId = sales.Id, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            var store = new EfIdentityStore(db);
            Assert.True((await store.GetEffectiveGrantsAsync(boss.Id, default)).IsTenantAdministrator);
            var seen = await store.GetEffectiveGrantsAsync(seller.Id, default);
            Assert.False(seen.IsTenantAdministrator);
            Assert.Equal(["Identity.Roles.Read", "Identity.Users.Read"], seen.Permissions.Order(StringComparer.Ordinal));
            Assert.Empty((await store.GetEffectiveGrantsAsync(off.Id, default)).Permissions);
            Assert.Equal(1, await store.CountEnabledHoldersOfRoleAsync(sales.Id, default));
            Assert.Equal(1, await store.CountActiveHoldersOfRoleAsync(sales.Id, default));
            Assert.Equal(2, (await store.ListPrincipalsAsync(10, null, [PrincipalStatus.Active, PrincipalStatus.Disabled], null, default)).Items.Count(static p => p.Email is "seller@x.example" or "off@x.example"));
            Assert.Equal(2, await store.CountAssignmentsOfRoleAsync(sales.Id, default));
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var db = Context(database);
            var elsewhere = await new EfIdentityStore(db).GetEffectiveGrantsAsync(boss.Id, default);
            Assert.False(elsewhere.IsTenantAdministrator);
            Assert.Empty(elsewhere.Permissions);
        }
    }

    [Fact]
    public async Task Only_an_active_user_of_the_tenant_is_a_member_of_the_Everyone_role_and_no_role_is_needed()
    {
        var database = Guid.NewGuid().ToString();
        var active = NewPrincipal("active@x.example", "https://idp", "1", PrincipalStatus.Active);
        var invited = NewPrincipal("invited@x.example");
        var off = NewPrincipal("off@x.example", "https://idp", "3", PrincipalStatus.Disabled);
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.AddRange(active, invited, off);
            await db.SaveChangesAsync();
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            var store = new EfIdentityStore(db);
            Assert.True(await store.IsActiveUserAsync(active.Id, default));
            Assert.False(await store.IsActiveUserAsync(invited.Id, default));
            Assert.False(await store.IsActiveUserAsync(off.Id, default));
            Assert.False(await store.IsActiveUserAsync(Guid.CreateVersion7(), default));
        }

        // The same person is nobody in another tenant.
        using (AmbientTenantContext.Use(TenantB))
        {
            await using var db = Context(database);
            Assert.False(await new EfIdentityStore(db).IsActiveUserAsync(active.Id, default));
        }
    }

    [Fact]
    public async Task Paging_filtering_and_searching_users_translate_on_the_provider_and_ignore_case()
    {
        var database = Guid.NewGuid().ToString();
        var start = DateTimeOffset.UtcNow;
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            for (var i = 0; i < 5; i++)
            {
                var principal = NewPrincipal($"user{i}@x.example", status: i == 1 ? PrincipalStatus.Disabled : PrincipalStatus.Invited);
                principal.DisplayName = $"Person {i}";
                principal.CreatedAt = start.AddMinutes(i);
                db.Add(principal);
            }

            await db.SaveChangesAsync();
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            var store = new EfIdentityStore(db);
            var first = await store.ListPrincipalsAsync(2, null, [], null, default);
            Assert.Equal(["user4@x.example", "user3@x.example"], first.Items.Select(static p => p.Email));
            Assert.True(first.HasMore);
            var last = first.Items[^1];
            var second = await store.ListPrincipalsAsync(2, new IdentityPosition(last.CreatedAt, last.Id), [], null, default);
            Assert.Equal(["user2@x.example", "user1@x.example"], second.Items.Select(static p => p.Email));
            Assert.Equal(["user1@x.example"], (await store.ListPrincipalsAsync(10, null, [PrincipalStatus.Disabled], null, default)).Items.Select(static p => p.Email));
            Assert.Equal(["user3@x.example"], (await store.ListPrincipalsAsync(10, null, [], "PERSON 3", default)).Items.Select(static p => p.Email));
            Assert.Equal(["user3@x.example"], (await store.ListPrincipalsAsync(10, null, [], "USER3@", default)).Items.Select(static p => p.Email));
            Assert.Equal((5, 1), (await store.CountPrincipalsAsync([], null, default), await store.CountPrincipalsAsync([PrincipalStatus.Disabled], null, default)));
        }
    }

    [Fact]
    public async Task The_search_of_people_reads_only_active_users_of_the_tenant_and_orders_by_code_point_whatever_the_collation()
    {
        var database = Guid.NewGuid().ToString();
        var names = new[] { "b", "B", "a", "\u00E1", "\uFF21 wide", "\U0001F600 smile", "ann@x.example", "Ann", "ann" };
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            for (var i = 0; i < names.Length; i++)
            {
                var person = NewPrincipal($"p{i}@x.example", "https://idp", "s" + i, PrincipalStatus.Active);
                person.DisplayName = names[i];
                db.Add(person);
            }

            var disabled = NewPrincipal("off@x.example", "https://idp", "off", PrincipalStatus.Disabled);
            disabled.DisplayName = "Disabled";
            var invited = NewPrincipal("in@x.example");
            invited.DisplayName = "Invited";
            db.AddRange(disabled, invited, NewPrincipal("unnamed@x.example", "https://idp", "un", PrincipalStatus.Active));
            await db.SaveChangesAsync();
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var db = Context(database);
            var other = NewPrincipal("other@y.example", "https://idp", "other", PrincipalStatus.Active);
            other.DisplayName = "Other tenant";
            db.Add(other);
            await db.SaveChangesAsync();
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            var people = await new EfIdentityStore(db).GetActiveUserNamesAsync(default);
            Assert.Equal(names.Length + 1, people.Count);
            Assert.DoesNotContain(people, static p => p.DisplayName is "Disabled" or "Invited" or "Other tenant");

            // Code point order: upper case before lower case, U+00E1 after "b", U+FF21 before the character above U+FFFF (a binary collation of UTF-16 would put the latter first), the names with an at sign and no name last.
            var page = PrincipalSearch.Page(people, null, null, 200);
            Assert.Equal(["Ann", "B", "a", "ann", "b", "\u00E1", "\uFF21 wide", "\U0001F600 smile", null, null], page.Items.Select(static i => i.DisplayName));

            // Matching ignores case and sees no address.
            Assert.Equal(["Ann", "ann"], PrincipalSearch.Page(people, "ANN", null, 200).Items.Select(static i => i.DisplayName));
            Assert.Empty(PrincipalSearch.Page(people, "x.example", null, 200).Items);
        }
    }

    private sealed class ServiceContext(DbContextOptions<ServiceContext> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models);

    private sealed class ActiveTenants : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(new(id, "t", TenantStatus.Active));

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    private ServiceProvider Host(string database, Action<IdentityOptions>? options = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ITenantDirectory, ActiveTenants>();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddEolent(modules => modules.AddModule(new TenantsModule()).AddModule(new Eolent.Audit.Api.AuditModule()).AddModule(new IdentityModule()));
        services.AddEolentTenancy();
        services.AddEolentAuthorization();
        services.AddEolentData<ServiceContext>((_, options) => UseProvider(options, database));
        services.AddEolentAudit();
        if (options is not null)
        {
            // The tenants module brought its database directory; the sign-in asks it whether the tenant exists, and these tests have no tenant rows.
            services.Replace(ServiceDescriptor.Singleton<ITenantDirectory, ActiveTenants>());
            services.PostConfigure(options);
        }

        return services.BuildServiceProvider(validateScopes: true);
    }

    [Fact]
    public async Task The_directory_gives_the_active_holders_of_a_role_by_name_and_the_contacts_of_active_users_only()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();
        var third = Guid.CreateVersion7();
        await using var scope = host.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IdentityService>();
        await service.SeedAsync(first, "first@x.example", true, [], CancellationToken.None);
        await service.SeedAsync(second, "second@x.example", true, [], CancellationToken.None);
        await service.SeedAsync(third, "third@x.example", true, [], CancellationToken.None);
        await service.DisableAsync(second, CancellationToken.None);
        var name = (await scope.ServiceProvider.GetRequiredService<IIdentityStore>().GetAdministratorRoleAsync(CancellationToken.None))!.Name;

        var holders = await service.GetRoleHolderIdsAsync(name.ToUpperInvariant(), CancellationToken.None);

        // The order is the database's (stable between calls), not .NET's Guid order: compare as sets.
        Assert.Equal(new[] { first, third }.ToHashSet(), holders.ToHashSet());
        Assert.Empty(await service.GetRoleHolderIdsAsync("No such role", CancellationToken.None));
        var contacts = await service.GetContactsAsync([first, second, Guid.NewGuid()], CancellationToken.None);
        Assert.Equal("first@x.example", Assert.Single(contacts).Email);

        // A made-up address of a person who signed in without a verified one is not given out; the person is still a contact.
        var made = Guid.CreateVersion7();
        await service.SeedAsync(made, "abc123@issuer.invalid", true, [], CancellationToken.None);
        var placeholder = Assert.Single(await service.GetContactsAsync([made], CancellationToken.None));
        Assert.Null(placeholder.Email);
    }

    [Fact]
    public async Task Two_requests_that_take_two_different_administrators_away_at_the_same_time_leave_one()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();
        await using (var scope = host.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<IdentityService>();
            await service.SeedAsync(first, "first@x.example", true, [], CancellationToken.None);
            await service.SeedAsync(second, "second@x.example", true, [], CancellationToken.None);
        }

        async Task<string> DisableAsync(Guid id)
        {
            await using var scope = host.CreateAsyncScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<IdentityService>().DisableAsync(id, CancellationToken.None);
                return "disabled";
            }
            catch (EolentException refused) when (refused.Code == IdentityService.LastAdministrator)
            {
                return "refused";
            }
        }

        var outcomes = await Task.WhenAll(DisableAsync(first), DisableAsync(second));
        Assert.Equal(["disabled", "refused"], outcomes.Order(StringComparer.Ordinal));
        await using var check = host.CreateAsyncScope();
        var admin = await check.ServiceProvider.GetRequiredService<IIdentityStore>().GetAdministratorRoleAsync(CancellationToken.None);
        Assert.Equal(1, await check.ServiceProvider.GetRequiredService<IIdentityStore>().CountActiveHoldersOfRoleAsync(admin!.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Host_operators_and_roles_are_unique_where_they_must_be_and_the_effective_host_grants_follow_the_roles()
    {
        var database = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow;
        var boss = new HostOperator { Id = Guid.CreateVersion7(), Issuer = "https://idp", Subject = "1", Status = PrincipalStatus.Active, CreatedAt = now, UpdatedAt = now };
        var off = new HostOperator { Id = Guid.CreateVersion7(), Issuer = "https://idp", Subject = "2", Status = PrincipalStatus.Disabled, CreatedAt = now, UpdatedAt = now };
        var admin = new HostRole { Id = Guid.CreateVersion7(), Name = "Host administrator", NormalizedName = "host administrator", IsAdministrator = true, CreatedAt = now, UpdatedAt = now };
        var tenants = new HostRole { Id = Guid.CreateVersion7(), Name = "Tenants", NormalizedName = "tenants", CreatedAt = now, UpdatedAt = now };
        await using (var db = Context(database))
        {
            db.AddRange(boss, off, admin, tenants);
            db.Add(new HostRoleGrant { Id = Guid.CreateVersion7(), RoleId = tenants.Id, Permission = "Tenants.Tenants.Read", CreatedAt = now });
            db.AddRange(
                new HostRoleAssignment { Id = Guid.CreateVersion7(), OperatorId = boss.Id, RoleId = admin.Id, CreatedAt = now },
                new HostRoleAssignment { Id = Guid.CreateVersion7(), OperatorId = off.Id, RoleId = tenants.Id, CreatedAt = now });
            await db.SaveChangesAsync();
        }

        await using (var db = Context(database))
        {
            db.Add(new HostOperator { Id = Guid.CreateVersion7(), Issuer = "https://idp", Subject = "1", CreatedAt = now, UpdatedAt = now });
            await Rejects.SaveAsync(() => db.SaveChangesAsync());
        }

        await using (var db = Context(database))
        {
            db.Add(new HostRole { Id = Guid.CreateVersion7(), Name = "TENANTS", NormalizedName = "tenants", CreatedAt = now, UpdatedAt = now });
            await Rejects.SaveAsync(() => db.SaveChangesAsync());
        }

        await using (var db = Context(database))
        {
            var store = new EfHostStore(db);
            Assert.True((await store.GetEffectiveGrantsAsync(boss.Id, default)).IsTenantAdministrator);
            Assert.Empty((await store.GetEffectiveGrantsAsync(off.Id, default)).Permissions);
            Assert.Equal(1, await store.CountActiveHoldersOfRoleAsync(admin.Id, default));
            Assert.Equal(1, await store.CountAssignmentsOfRoleAsync(tenants.Id, default));
            Assert.Equal(2, await store.CountOperatorsAsync(default));
            Assert.Equal(boss.Id, (await store.FindOperatorAsync("https://idp", "1", default))!.Id);
        }
    }

    [Fact]
    public async Task Instances_that_start_together_with_the_same_bootstrap_create_one_set_of_operators()
    {
        using var host = Host(Guid.NewGuid().ToString());

        async Task<string> StartAsync()
        {
            await using var scope = host.CreateAsyncScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<HostService>().BootstrapAsync([new BootstrapOperator { Issuer = "https://idp", Subject = "a" }, new BootstrapOperator { Issuer = "https://idp", Subject = "b" }], CancellationToken.None);
                return "created";
            }
            catch (UniqueViolationException)
            {
                // What the startup of the module tolerates: another instance created them first.
                return "lost";
            }
        }

        var outcomes = await Task.WhenAll(StartAsync(), StartAsync(), StartAsync());
        Assert.Contains("created", outcomes);
        await using var check = host.CreateAsyncScope();
        var store = check.ServiceProvider.GetRequiredService<IHostStore>();
        Assert.Equal(2, await store.CountOperatorsAsync(default));
        var admin = (await store.GetAdministratorRoleAsync(default))!;
        Assert.Equal(2, await store.CountActiveHoldersOfRoleAsync(admin.Id, default));
    }

    [Fact]
    public async Task The_same_host_role_given_twice_at_the_same_time_is_held_once()
    {
        using var host = Host(Guid.NewGuid().ToString());
        Guid operatorId;
        Guid roleId;
        await using (var scope = host.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<HostService>();
            operatorId = (await service.CreateOperatorAsync(new CreateHostOperator("https://idp", "z"), CancellationToken.None)).Id;
            roleId = (await service.CreateRoleAsync(new CreateRole("Readers"), CancellationToken.None)).Id;
        }

        async Task AssignAsync()
        {
            await using var scope = host.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<HostService>().AssignAsync(operatorId, roleId, CancellationToken.None);
        }

        // The caller of a host assignment is a host principal (the role has no permissions, so it holds all it gives).
        using var caller = Eolent.Kernel.Authorization.AmbientCaller.Use(new Eolent.Kernel.Authorization.Caller(Eolent.Kernel.Authorization.PrincipalKind.Host, Guid.NewGuid()));
        await Task.WhenAll(AssignAsync(), AssignAsync(), AssignAsync());
        await using var check = host.CreateAsyncScope();
        Assert.Single(await check.ServiceProvider.GetRequiredService<IHostStore>().GetAssignmentsOfOperatorAsync(operatorId, default));
    }

    [Fact]
    public async Task A_last_seen_write_that_loses_to_a_disable_reports_the_stored_status_and_one_that_wins_reports_nothing()
    {
        using var host = Host(Guid.NewGuid().ToString());
        await using (var scope = host.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<HostService>().BootstrapAsync([new BootstrapOperator { Issuer = "https://idp", Subject = "a" }, new BootstrapOperator { Issuer = "https://idp", Subject = "b" }], CancellationToken.None);
        }

        Guid id;
        await using (var scope = host.CreateAsyncScope())
        {
            id = (await scope.ServiceProvider.GetRequiredService<IHostStore>().FindOperatorAsync("https://idp", "a", default))!.Id;
        }

        // The sign-in reads the operator, a parallel request disables it, and the sign-in then writes the time of the last sign-in: the write loses and the stored status is Disabled.
        await using (var reading = host.CreateAsyncScope())
        {
            var store = reading.ServiceProvider.GetRequiredService<IHostStore>();
            var operatorRead = (await store.GetOperatorAsync(id, default))!;
            await using (var other = host.CreateAsyncScope())
            {
                await other.ServiceProvider.GetRequiredService<HostService>().DisableOperatorAsync(id, CancellationToken.None);
            }

            operatorRead.LastSeenAt = DateTimeOffset.UtcNow;
            Assert.Equal(PrincipalStatus.Disabled, await store.TrySaveLastSeenAsync(id, default));
        }

        // Without a parallel change the write is saved and nothing is reported.
        await using var again = host.CreateAsyncScope();
        var second = again.ServiceProvider.GetRequiredService<IHostStore>();
        var other2 = (await second.FindOperatorAsync("https://idp", "b", default))!;
        other2.LastSeenAt = DateTimeOffset.UtcNow;
        Assert.Null(await second.TrySaveLastSeenAsync(other2.Id, default));
    }

    [Fact]
    public async Task Two_requests_that_disable_two_different_host_administrators_at_the_same_time_leave_one()
    {
        using var host = Host(Guid.NewGuid().ToString());
        await using (var scope = host.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<HostService>().BootstrapAsync([new BootstrapOperator { Issuer = "https://idp", Subject = "a" }, new BootstrapOperator { Issuer = "https://idp", Subject = "b" }], CancellationToken.None);
        }

        Guid[] ids;
        await using (var scope = host.CreateAsyncScope())
        {
            ids = [.. (await scope.ServiceProvider.GetRequiredService<HostService>().ListOperatorsAsync(10, null, CancellationToken.None)).Items.Select(static o => o.Id)];
        }

        async Task<string> DisableAsync(Guid id)
        {
            await using var scope = host.CreateAsyncScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<HostService>().DisableOperatorAsync(id, CancellationToken.None);
                return "disabled";
            }
            catch (EolentException refused) when (refused.Code == HostService.LastAdministrator)
            {
                return "refused";
            }
        }

        var outcomes = await Task.WhenAll(ids.Select(DisableAsync));
        Assert.Equal(["disabled", "refused"], outcomes.Order(StringComparer.Ordinal));
        await using var check = host.CreateAsyncScope();
        var store = check.ServiceProvider.GetRequiredService<IHostStore>();
        Assert.Equal(1, await store.CountActiveHoldersOfRoleAsync((await store.GetAdministratorRoleAsync(default))!.Id, default));
    }

    [Fact]
    public async Task First_requests_of_a_person_who_moves_from_the_former_issuer_arrive_together_and_end_with_one_move_and_one_person()
    {
        const string Former = "https://old.example";
        const string Current = "https://new.example";
        using var host = Host(Guid.NewGuid().ToString(), static options =>
        {
            options.PrincipalCacheDuration = TimeSpan.Zero;
            options.FormerIssuer.Issuer = Former;
            options.FormerIssuer.Until = DateTimeOffset.UtcNow.AddDays(30).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        });
        var users = new List<(Guid Id, string Subject)>();
        for (var i = 0; i < 4; i++)
        {
            await using var scope = host.CreateAsyncScope();
            using var tenant = AmbientTenantContext.Use(TenantA);
            var store = scope.ServiceProvider.GetRequiredService<IIdentityStore>();
            var now = DateTimeOffset.UtcNow;
            var principal = new Principal { Id = Guid.CreateVersion7(), Issuer = Former, Subject = "old-" + i, Email = $"mover{i}@x.example", Status = PrincipalStatus.Active, CreatedAt = now, UpdatedAt = now };
            store.AddPrincipal(principal);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            users.Add((principal.Id, "new-" + i));
        }

        var transformation = host.GetRequiredService<Microsoft.AspNetCore.Authentication.IClaimsTransformation>();
        async Task<string?> SignInAsync(int index)
        {
            var claims = new[]
            {
                new System.Security.Claims.Claim("iss", Current),
                new System.Security.Claims.Claim("sub", users[index].Subject),
                new System.Security.Claims.Claim("tenant_id", TenantA.ToString()),
                new System.Security.Claims.Claim("email", $"mover{index}@x.example"),
                new System.Security.Claims.Claim("email_verified", "true"),
            };
            var result = await transformation.TransformAsync(new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(claims, "test")));
            return result.FindFirst("sub")?.Value;
        }

        // Eight requests per person, all at once: every one is answered as the same person, whichever wins.
        var answers = await Task.WhenAll(Enumerable.Range(0, 4).SelectMany(static i => Enumerable.Repeat(i, 8)).Select(SignInAsync));
        var expected = Enumerable.Range(0, 4).SelectMany(i => Enumerable.Repeat(users[i].Id.ToString(), 8)).ToArray();
        Assert.Equal(expected, answers);

        await using var check = host.CreateAsyncScope();
        using var established = AmbientTenantContext.Use(TenantA);
        var checkStore = check.ServiceProvider.GetRequiredService<IIdentityStore>();
        foreach (var (id, subject) in users)
        {
            var moved = (await checkStore.GetPrincipalAsync(id, CancellationToken.None))!;
            Assert.Equal((Current, subject), (moved.Issuer, moved.Subject));
        }

        Assert.Equal(4, (await checkStore.ListPrincipalsAsync(50, null, [], null, CancellationToken.None)).Items.Count);
        var context = (EolentDbContext)check.ServiceProvider.GetRequiredService<ServiceContext>();
        Assert.Equal(4, await context.Outbox.CountAsync(static r => r.Type == "identity.user.moved"));
    }

    private static string ResetOutcome(Func<Task> work)
    {
        try
        {
            work().GetAwaiter().GetResult();
            return "reset";
        }
        catch (EolentException refused)
        {
            return refused.Code;
        }
    }

    [Fact]
    public async Task Two_resets_that_give_the_same_new_address_to_two_users_at_the_same_time_leave_one_with_it()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (caller, first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await using (var scope = host.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<IdentityService>();
            await service.SeedAsync(caller, "caller@x.example", true, [], CancellationToken.None);
            await service.SeedAsync(first, "first@x.example", false, [], CancellationToken.None);
            await service.SeedAsync(second, "second@x.example", false, [], CancellationToken.None);
        }

        using var asAdministrator = Eolent.Kernel.Authorization.AmbientCaller.Use(new Eolent.Kernel.Authorization.Caller(Eolent.Kernel.Authorization.PrincipalKind.User, caller, TenantA));
        string Reset(Guid id) => ResetOutcome(async () =>
        {
            await using var scope = host.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IdentityService>().ResetSignInAsync(id, "same@x.example", CancellationToken.None);
        });

        var outcomes = await Task.WhenAll(Task.Run(() => Reset(first)), Task.Run(() => Reset(second)));
        Assert.Equal([IdentityService.EmailTaken, "reset"], outcomes.Order(StringComparer.Ordinal));
        await using var check = host.CreateAsyncScope();
        var holder = await check.ServiceProvider.GetRequiredService<IIdentityStore>().FindPrincipalByEmailAsync("same@x.example", CancellationToken.None);
        Assert.NotNull(holder);
        Assert.Equal(PrincipalStatus.Invited, holder.Status);
    }

    [Fact]
    public async Task Two_resets_of_two_different_administrators_at_the_same_time_by_somebody_who_is_none_leave_one_active()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (deputy, first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await using (var scope = host.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<IdentityService>();
            await service.SeedAsync(first, "first@x.example", true, [], CancellationToken.None);
            await service.SeedAsync(second, "second@x.example", true, [], CancellationToken.None);
            var everything = scope.ServiceProvider.GetRequiredService<Eolent.Kernel.Authorization.IPermissionCatalog>().TenantPermissions.Select(static p => p).ToList();
            await service.SeedAsync(deputy, "deputy@x.example", false, everything, CancellationToken.None);
        }

        using var asDeputy = Eolent.Kernel.Authorization.AmbientCaller.Use(new Eolent.Kernel.Authorization.Caller(Eolent.Kernel.Authorization.PrincipalKind.User, deputy, TenantA));
        string Reset(Guid id) => ResetOutcome(async () =>
        {
            await using var scope = host.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IdentityService>().ResetSignInAsync(id, null, CancellationToken.None);
        });

        var outcomes = await Task.WhenAll(Task.Run(() => Reset(first)), Task.Run(() => Reset(second)));
        Assert.Equal([IdentityService.LastAdministrator, "reset"], outcomes.Order(StringComparer.Ordinal));
        await using var check = host.CreateAsyncScope();
        var admin = await check.ServiceProvider.GetRequiredService<IIdentityStore>().GetAdministratorRoleAsync(CancellationToken.None);
        Assert.Equal(1, await check.ServiceProvider.GetRequiredService<IIdentityStore>().CountActiveHoldersOfRoleAsync(admin!.Id, CancellationToken.None));
    }

    [Fact]
    public async Task The_filter_awaiting_a_move_translates_on_the_provider_and_compares_the_former_issuer_exactly_when_the_rule_is_on()
    {
        var database = Guid.NewGuid().ToString();
        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            db.Add(NewPrincipal("old1@x.example", "https://old.example", "1", PrincipalStatus.Active));
            db.Add(NewPrincipal("old2@x.example", "https://old.example", "2", PrincipalStatus.Disabled));
            db.Add(NewPrincipal("new@x.example", "https://new.example", "3", PrincipalStatus.Active));
            db.Add(NewPrincipal("invited@x.example"));
            await db.SaveChangesAsync();
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var db = Context(database);
            var store = new EfIdentityStore(db);
            static IEnumerable<string> Emails(PrincipalPage page) => page.Items.Select(static p => p.Email).Order(StringComparer.Ordinal);
            Assert.Equal(["old1@x.example", "old2@x.example"], Emails(await store.ListPrincipalsAsync(10, null, [], null, new AwaitingMoveFilter(true, "https://old.example"), default)));
            Assert.Equal(["invited@x.example", "new@x.example"], Emails(await store.ListPrincipalsAsync(10, null, [], null, new AwaitingMoveFilter(false, "https://old.example"), default)));
            Assert.Equal(1, await store.CountPrincipalsAsync([PrincipalStatus.Disabled], null, new AwaitingMoveFilter(true, "https://old.example"), default));

            // The rule is off: nobody waits and everybody is "not waiting".
            Assert.Empty((await store.ListPrincipalsAsync(10, null, [], null, new AwaitingMoveFilter(true, null), default)).Items);
            Assert.Equal(4, (await store.ListPrincipalsAsync(10, null, [], null, new AwaitingMoveFilter(false, null), default)).Items.Count);
        }
    }
}

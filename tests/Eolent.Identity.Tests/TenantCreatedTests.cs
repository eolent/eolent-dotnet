using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Kernel.Tenants;
using Eolent.Tenants.Application;
using Eolent.Tenants.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Identity.Tests;

/// <summary>A new tenant, end to end through the outbox: its administrator role, its first administrator, and the address that never enters the event.</summary>
public sealed class TenantCreatedTests : IDisposable
{
    private readonly IdentityHost _host = new();

    public void Dispose() => _host.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private async Task<(string? Email, bool HasAdministratorRole)> WaitForAdministratorAsync(Guid tenantId)
    {
        for (var attempt = 0; attempt < 150; attempt++)
        {
            await using var scope = _host.Services.CreateAsyncScope();
            using var tenant = AmbientTenantContext.Use(tenantId);
            var service = scope.ServiceProvider.GetRequiredService<IdentityService>();
            var users = (await service.ListUsersAsync(10, null, [], null, CancellationToken.None)).Items;
            if (users.Count > 0)
            {
                var roleIds = (await service.RoleIdsOfAsync([users[0].Id], CancellationToken.None)).GetValueOrDefault(users[0].Id) ?? [];
                var role = (await service.ListRolesAsync(10, null, CancellationToken.None)).Items.Single(static r => r.IsAdministrator);
                return (users[0].Email, roleIds.Contains(role.Id));
            }

            await Task.Delay(100);
        }

        return (null, false);
    }

    [Fact]
    public async Task A_tenant_created_with_an_administrator_gets_the_administrator_role_and_the_invitation_and_the_address_is_handed_over_once()
    {
        Guid id;
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var tenants = scope.ServiceProvider.GetRequiredService<TenantService>();
            id = (await tenants.CreateAsync(new CreateTenant("gamma", "Gamma", new AdministratorRequest("Boss@Gamma.Example")), CancellationToken.None)).Id;
        }

        var (email, administrator) = await WaitForAdministratorAsync(id);
        Assert.Equal("boss@gamma.example", email);
        Assert.True(administrator);

        // The address is taken out of the tenants module once the identity module has used it: a step of its own after the invitation, so the test waits for it (on a busy machine the
        // invitation can be seen before the address is gone).
        string? left = "not read";
        for (var attempt = 0; attempt < 100 && left is not null; attempt++)
        {
            await using var after = _host.Services.CreateAsyncScope();
            left = await after.ServiceProvider.GetRequiredService<ITenantAdministratorHandover>().FindAsync(id, CancellationToken.None);
            if (left is not null)
            {
                await Task.Delay(50);
            }
        }

        Assert.Null(left);
    }

    [Fact]
    public async Task A_tenant_created_without_an_administrator_still_gets_its_administrator_role()
    {
        Guid id;
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            id = (await scope.ServiceProvider.GetRequiredService<TenantService>().CreateAsync(new CreateTenant("delta", "Delta"), CancellationToken.None)).Id;
        }

        for (var attempt = 0; attempt < 150; attempt++)
        {
            await using var scope = _host.Services.CreateAsyncScope();
            using var tenant = AmbientTenantContext.Use(id);
            var roles = (await scope.ServiceProvider.GetRequiredService<IdentityService>().ListRolesAsync(10, null, CancellationToken.None)).Items;
            if (roles.Any(static r => r.IsAdministrator))
            {
                Assert.Empty((await scope.ServiceProvider.GetRequiredService<IdentityService>().ListUsersAsync(10, null, [], null, CancellationToken.None)).Items);
                return;
            }

            await Task.Delay(100);
        }

        Assert.Fail("The administrator role of the new tenant was not created.");
    }
}

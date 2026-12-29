using System;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Loading;

namespace Eolent.Kernel.Tests;

public sealed class LoadScopeTests
{
    [Fact]
    public async Task An_exception_leaves_no_scope_behind()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            using var scope = LoadScope.Enter();
            await Task.Yield();
            Assert.True(LoadScope.IsActive);
            throw new InvalidOperationException("a failing create");
        });

        Assert.False(LoadScope.IsActive);
    }

    [Fact]
    public void A_request_with_a_caller_cannot_open_one()
    {
        using var caller = AmbientCaller.Use(new Caller(PrincipalKind.User, Guid.CreateVersion7(), Guid.CreateVersion7()));

        Assert.Throws<InvalidOperationException>(LoadScope.Enter);
        Assert.False(LoadScope.IsActive);
    }

    [Fact]
    public void A_second_scope_is_refused()
    {
        using var scope = LoadScope.Enter();

        Assert.Throws<InvalidOperationException>(LoadScope.Enter);
    }

    [Fact]
    public void The_only_way_in_is_not_public()
        => Assert.DoesNotContain(typeof(LoadScope).GetMethods(), static m => m.IsStatic && m.ReturnType == typeof(IDisposable));
}

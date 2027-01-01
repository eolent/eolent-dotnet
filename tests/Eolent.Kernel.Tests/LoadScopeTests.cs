using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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
    {
        var ways = typeof(LoadScope).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Where(static m => m.ReturnType == typeof(IDisposable));

        var way = Assert.Single(ways);
        Assert.True(way.IsAssembly);
    }

    [Fact]
    public void The_entry_of_a_load_is_refused_inside_the_scope()
    {
        // The refusal comes before the trail touches anything it was made with.
        var trail = (Eolent.Kernel.Audit.AuditTrail)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Eolent.Kernel.Audit.AuditTrail));
        using (LoadScope.Enter())
        {
            Assert.Throws<InvalidOperationException>((Action)(() => trail.RecordLoad("sales", "Customer", 1)));
        }
    }

    [Fact]
    public void The_first_id_is_the_records_own_and_the_further_ones_are_counted_from_1()
    {
        using var scope = LoadScope.Enter();
        var own = Guid.CreateVersion7();
        var asked = new List<int>();
        var load = LoadScope.Current!;
        using (load.Item(own, further =>
        {
            asked.Add(further);
            return Guid.CreateVersion7();
        }))
        {
            Assert.Equal(own, load.NextId());
            Assert.NotEqual(own, load.NextId());
            load.NextId();
        }

        // 0 stands for the record itself where the ids are derived, so a further row never asks for it.
        Assert.Equal([1, 2], asked);
        Assert.Null(load.NextId());
    }
}

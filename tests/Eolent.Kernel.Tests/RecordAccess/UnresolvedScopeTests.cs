using System;
using Eolent.Kernel.Errors;
using Eolent.Kernel.RecordAccess;

namespace Eolent.Kernel.Tests.RecordAccess;

// A scope that could not be resolved (the external permission service did not answer) is carried, not thrown: a request that touches no owned entity is served, and the filter of an owned entity gets 503.
public sealed class UnresolvedScopeTests
{
    private static RecordScope Scope() => RecordScope.Unresolved(new EolentUnavailableException("The permission service did not answer.", new InvalidOperationException("down")));

    [Fact]
    public void Creating_the_scope_does_not_throw()
    {
        var scope = Scope();

        Assert.False(scope.IsSystem);
    }

    [Fact]
    public void Every_read_of_it_is_503()
    {
        var scope = Scope();

        Assert.Equal(503, Assert.Throws<EolentUnavailableException>(() => scope.UserId).Status);
        Assert.Throws<EolentUnavailableException>(() => scope.DepartmentIds);
        Assert.Throws<EolentUnavailableException>(() => scope.ReadAll);
        Assert.Throws<EolentUnavailableException>(() => scope.WriteAll);
        Assert.Throws<EolentUnavailableException>(() => scope.SeesAll("registers.Register"));
        Assert.Throws<EolentUnavailableException>(() => scope.WritesAll("registers.Register"));
    }
}

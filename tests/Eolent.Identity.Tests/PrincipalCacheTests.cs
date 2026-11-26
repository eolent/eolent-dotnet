using System;
using Eolent.Identity.Application;

namespace Eolent.Identity.Tests;

/// <summary>The per-instance memory of which principal a token belongs to: an answer read before a principal was invalidated is not remembered.</summary>
public sealed class PrincipalCacheTests
{
    [Fact]
    public void An_answer_read_before_an_invalidation_is_not_remembered_after_it()
    {
        var cache = new PrincipalCache(new IdentityOptions(), TimeProvider.System);
        var key = PrincipalCache.Key(Guid.NewGuid(), "issuer", "subject");
        var person = Guid.NewGuid();

        // A sign-in reads the person as active, the person is disabled meanwhile, and the sign-in then writes what it read.
        var version = cache.Version;
        cache.Invalidate(person);
        cache.Set(key, person, maySignIn: true, version);
        Assert.Null(cache.TryGet(key));

        // A sign-in that read after the invalidation is remembered.
        cache.Set(key, person, maySignIn: true, cache.Version);
        Assert.Equal((person, true), cache.TryGet(key));
        cache.Invalidate(person);
        Assert.Null(cache.TryGet(key));
    }
}

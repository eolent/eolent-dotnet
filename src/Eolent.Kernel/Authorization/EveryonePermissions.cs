using System;
using System.Collections.Frozen;
using System.Collections.Generic;

namespace Eolent.Kernel.Authorization;

/// <summary>
/// The permissions that a manifest may declare with <c>heldByEveryone</c>, so that every active user of a tenant holds them through the built-in Everyone role (hub ADR 0038). The list is the one in
/// <c>spec/permissions.md</c> section 2: adding a permission is a change to that contract, made in a hub pull request first. A manifest that sets the property on any other permission is refused when it is loaded.
/// </summary>
public static class EveryonePermissions
{
    /// <summary>The names of the people of a tenant, for picking one.</summary>
    public const string PeopleRead = "Identity.People.Read";

    /// <summary>The list of the spec. Keep it equal to the spec's.</summary>
    public static IReadOnlySet<string> Allowed { get; } = new[] { PeopleRead }.ToFrozenSet(StringComparer.Ordinal);
}

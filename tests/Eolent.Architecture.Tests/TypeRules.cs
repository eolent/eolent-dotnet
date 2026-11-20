using System.Collections.Generic;
using System.Reflection;
using NetArchTest.Rules;

namespace Eolent.Architecture.Tests;

/// <summary>Checks the compiled types of a layer assembly against the layer's banned namespaces.</summary>
internal static class TypeRules
{
    /// <returns>The full names of the types that depend on a banned namespace.</returns>
    public static IReadOnlyList<string> Violations(Assembly assembly, IReadOnlyList<string> bannedNamespaces, string? inNamespace = null)
    {
        var types = Types.InAssembly(assembly);
        var result = (inNamespace is null
            ? types.ShouldNot().HaveDependencyOnAny([.. bannedNamespaces])
            : types.That().ResideInNamespaceStartingWith(inNamespace).ShouldNot().HaveDependencyOnAny([.. bannedNamespaces])).GetResult();
        return result.FailingTypeNames ?? [];
    }
}

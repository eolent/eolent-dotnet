using System.Collections.Generic;
using System.Reflection;
using NetArchTest.Rules;

namespace Eolent.Architecture;

/// <summary>Checks the compiled types of a layer assembly against the layer's banned namespaces.</summary>
public static class TypeRules
{
    /// <summary>The full names of the types that depend on a banned namespace.</summary>
    public static IReadOnlyList<string> Violations(Assembly assembly, IReadOnlyList<string> bannedNamespaces, string? inNamespace = null)
    {
        var types = Types.InAssembly(assembly);
        var result = (inNamespace is null
            ? types.ShouldNot().HaveDependencyOnAny([.. bannedNamespaces])
            : types.That().ResideInNamespaceStartingWith(inNamespace).ShouldNot().HaveDependencyOnAny([.. bannedNamespaces])).GetResult();
        return result.FailingTypeNames ?? [];
    }
}

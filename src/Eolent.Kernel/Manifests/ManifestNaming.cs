using System;
using System.Linq;

namespace Eolent.Kernel.Manifests;

/// <summary>The naming rules of ADR 0004 that map a manifest name to .NET names.</summary>
public static class ManifestNaming
{
    /// <summary>The module name in PascalCase: each dot segment stays a segment, hyphens are removed (<c>user-admin</c> becomes <c>UserAdmin</c>).</summary>
    public static string PascalModule(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return string.Join('.', name.Split('.').Select(static segment => string.Concat(segment.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(static part => char.ToUpperInvariant(part[0]) + part[1..]))));
    }
}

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

    /// <summary>The module part of an <c>operationId</c> (spec/api-conventions.md section 2): dots and hyphens removed, the letter after each capitalised, the first letter lower case (<c>user-admin</c> becomes <c>userAdmin</c>).</summary>
    public static string CamelModule(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var parts = name.Split(['.', '-'], StringSplitOptions.RemoveEmptyEntries);
        return string.Concat(parts.Select(static (part, index) => index == 0 ? part : char.ToUpperInvariant(part[0]) + part[1..]));
    }
}

using System.Collections.Generic;

namespace Eolent.Kernel.Manifests;

/// <summary>What the host supports, which decides which manifests it must refuse to load.</summary>
public sealed record ManifestOptions
{
    /// <summary>The manifest format this kernel reads.</summary>
    public const string SupportedManifestVersion = "0.2";

    /// <summary>
    /// Whether the host records successful reads of entities that set <c>auditReads</c> (spec/audit.md).
    /// False until the audit module supports it, and a manifest that sets it is then refused.
    /// </summary>
    public bool SupportsAuditReads { get; init; }

    /// <summary>
    /// The permissions that may set <c>heldByEveryone</c>: <see cref="Eolent.Kernel.Authorization.EveryonePermissions.Allowed"/>, the list of spec/permissions.md section 2. Only the kernel's own tests replace it
    /// (it is internal), so no host can widen the list.
    /// </summary>
    internal IReadOnlySet<string> EveryonePermissionList { get; init; } = Eolent.Kernel.Authorization.EveryonePermissions.Allowed;
}

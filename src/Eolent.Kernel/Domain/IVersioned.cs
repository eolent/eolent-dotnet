namespace Eolent.Kernel.Domain;

/// <summary>
/// An entity that supports optimistic concurrency (spec/api-conventions.md section 7). The data layer gives <see cref="Version"/> a new value every time the row is added or changed and uses it as the concurrency token,
/// so a change made against a stale copy fails instead of overwriting a newer one. The API exposes it as the <c>version</c> property and as the strong <c>ETag</c>.
/// The value is opaque: visible ASCII characters other than the double quote, which is what an entity tag allows.
/// </summary>
public interface IVersioned
{
    /// <summary>The concurrency token and the version the API exposes. Never set it in module code: the data layer does.</summary>
    string Version { get; set; }
}

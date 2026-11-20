using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data;

/// <summary>
/// The persistence model a module ships: its entity configuration, nothing else. A module never ships migrations (they are
/// provider-specific, so each module times each database would multiply); the application that composes the modules owns the
/// migrations and generates them from the combined model (see docs/data-layer.md).
/// </summary>
public interface IModuleModel
{
    /// <summary>Adds the module's entities and their mapping to the application's model.</summary>
    void Configure(ModelBuilder modelBuilder);
}

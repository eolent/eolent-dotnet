using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Kernel.Data;

/// <summary>
/// What a module does when a row of another module is deleted: remove what it keeps about that row. Register it as a scoped service. It runs in every unit of work that deletes a tracked row, before the save,
/// so its changes, events and audit entries are in the same transaction. A soft delete is a change and not a deletion, and a deletion by query (<c>ExecuteDelete</c>, SQL) passes it by.
/// </summary>
public interface IDeletionHandler
{
    /// <summary>The rows this unit of work is about to delete. It changes data through the same context and never commits.</summary>
    Task DeletingAsync(IReadOnlyList<object> deleted, CancellationToken cancellationToken);
}

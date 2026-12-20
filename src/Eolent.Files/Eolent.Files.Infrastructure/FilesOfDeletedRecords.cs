using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Application;
using Eolent.Files.Contracts;
using Eolent.Kernel.Data;

namespace Eolent.Files.Infrastructure;

/// <summary>The files of a record go with its row, in the same unit of work (spec/files.md section 4), whoever wrote the delete.</summary>
public sealed class FilesOfDeletedRecords(IRecordFiles files, IEnumerable<RecordWithFiles> owners) : IDeletionHandler
{
    /// <inheritdoc />
    public async Task DeletingAsync(IReadOnlyList<object> deleted, CancellationToken cancellationToken)
    {
        foreach (var owner in owners)
        {
            foreach (var record in deleted.Where(owner.EntityType.IsInstanceOfType))
            {
                await files.RemoveAllAsync(new FileOwner(owner.OwnerType, owner.IdOf(record)), cancellationToken).ConfigureAwait(false);
            }
        }
    }
}

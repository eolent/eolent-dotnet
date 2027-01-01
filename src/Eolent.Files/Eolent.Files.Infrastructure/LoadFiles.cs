using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Application;
using Eolent.Files.Contracts;
using Eolent.Kernel.Loading;

namespace Eolent.Files.Infrastructure;

/// <summary>The old files of a load (spec/load.md section 11.2), added like any file of a record.</summary>
public sealed class LoadFiles(IRecordFiles files, IEnumerable<RecordWithFiles> owners) : ILoadFiles
{
    /// <inheritdoc />
    public bool Takes(string entity) => owners.Any(o => o.OwnerType == entity);

    /// <inheritdoc />
    public async Task<Guid> AddAsync(string entity, Guid recordId, string name, Stream content, CancellationToken cancellationToken)
        => (await files.AddAsync(new FileOwner(entity, recordId), new FileUpload(name, content), cancellationToken).ConfigureAwait(false)).Id;
}

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Kernel.Loading;

/// <summary>What a load uses to add an old file to a loaded record (spec/load.md section 11.2). The files module implements it: the kernel references no module.</summary>
public interface ILoadFiles
{
    /// <summary>Whether the records of <paramref name="entity"/> (<c>Module.Entity</c>) were registered to hold files.</summary>
    bool Takes(string entity);

    /// <summary>
    /// Adds a file to a record in the caller's unit of work, with the rules of the files module for names, types, sizes and scanning, and returns the id of the file. A refusal is an
    /// <see cref="Eolent.Kernel.Errors.EolentException"/> with a status of 4xx.
    /// </summary>
    Task<Guid> AddAsync(string entity, Guid recordId, string name, Stream content, CancellationToken cancellationToken);
}

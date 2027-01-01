using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Contracts;
using Eolent.Kernel.Audit;

namespace Eolent.Identity.Application;

/// <summary>The display names a history shows (spec/history.md section 3.4), read from the people of the current tenant when the history is read, a disabled person included.</summary>
public sealed class PersonNames(IPrincipalLookup people) : IPersonNames
{
    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Guid, string>> GetAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var names = new Dictionary<Guid, string>();
        foreach (var batch in ids.Distinct().Chunk(IPrincipalLookup.MaxItems))
        {
            foreach (var person in await people.GetManyAsync(batch, cancellationToken).ConfigureAwait(false))
            {
                if (!string.IsNullOrEmpty(person.DisplayName))
                {
                    names[person.Id] = person.DisplayName;
                }
            }
        }

        return names;
    }
}

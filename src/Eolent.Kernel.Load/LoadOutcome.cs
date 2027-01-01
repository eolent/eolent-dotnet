using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Load;

// What a run leaves for the check and the close, which are commands of their own: counts and the like in the state, a line per old row it has something to say about.
internal sealed record LoadOutcome(
    string Mapping,
    DateTimeOffset ReadAt,
    bool SourceUserCanWrite,
    IReadOnlyList<LoadEntryResult> Counts,
    IReadOnlyList<LoadChangedValue> ChangedValues,
    IReadOnlyDictionary<string, long> Series)
{
    public string ToJson() => JsonSerializer.Serialize(this, JsonSerializerOptions.Web);

    public static LoadOutcome Parse(string json) => JsonSerializer.Deserialize<LoadOutcome>(json, JsonSerializerOptions.Web)!;
}

public static partial class LoadRunner
{
    private sealed partial class Run
    {
        private async Task BeginAsync(CancellationToken cancellationToken)
        {
            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
                var source = request.Mapping.Source;
                var state = await db.Set<LoadStateRow>().SingleOrDefaultAsync(s => s.Source == source, cancellationToken).ConfigureAwait(false);
                if (state is null)
                {
                    db.Set<LoadStateRow>().Add(state = new LoadStateRow { Source = source });
                }

                state.Run++;
                state.Finished = false;
                state.Closed = false;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task FinishAsync(LoadResult result, IReadOnlyDictionary<string, long> series, CancellationToken cancellationToken)
        {
            var source = request.Mapping.Source;
            var lines = result.Rejected.Select(r => Line("rejected", r.Entity, r.LegacyId, r.Field, r.Code))
                .Concat(result.Listed.Select(l => Line(l.Conflict ? "conflict" : "listed", l.Entity, l.LegacyId, null, l.Code)))
                .ToList();
            for (var i = 0; i < lines.Count; i++)
            {
                lines[i].Number = i;
            }

            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var db = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
                await db.Set<LoadLineRow>().Where(l => l.Source == source).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
                foreach (var chunk in lines.Chunk(request.BatchSize))
                {
                    db.Set<LoadLineRow>().AddRange(chunk);
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    db.ChangeTracker.Clear();
                }

                var state = await db.Set<LoadStateRow>().SingleAsync(s => s.Source == source, cancellationToken).ConfigureAwait(false);
                state.Finished = true;
                state.Outcome = new LoadOutcome(request.Mapping.Fingerprint, result.ReadAt, result.SourceUserCanWrite, result.Entries, result.ChangedValues, series).ToJson();
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            LoadLineRow Line(string kind, string entity, string? legacyId, string? field, string code)
                => new() { Source = source, Kind = kind, Entity = entity, LegacyId = legacyId ?? string.Empty, LegacyKey = LegacyIds.Sha256(legacyId ?? string.Empty), Field = field ?? string.Empty, Code = code };
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.AspNetCore;

/// <summary>Checks or creates the rows of an import in one batch of the unit of work (spec/import.md). The limit of rows and the permissions are the caller's to check.</summary>
public static class ImportRunner
{
    /// <summary>The most items of <c>errors</c> in an answer.</summary>
    public const int MaxErrors = 1000;

    private const string Duplicate = "Eolent.Validation.Duplicate";
    private const string Invalid = "Eolent.Validation.Invalid";
    private const string UnknownValue = "Eolent.Validation.UnknownValue";

    /// <summary>
    /// Runs the import of <paramref name="rows"/>, each of which must be a JSON object, and records the entry of the import when it creates them. The errors have no <c>detail</c>: the endpoint adds it.
    /// </summary>
    public static async Task<ImportResponse> RunAsync<TRequest>(ImportAction<TRequest> import, IReadOnlyList<JsonElement> rows, bool dryRun, IServiceProvider services, JsonSerializerOptions json, CancellationToken cancellationToken)
        where TRequest : class
    {
        ArgumentNullException.ThrowIfNull(import);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(json);
        var unit = services.GetRequiredService<IUnitOfWork>();
        var response = await unit.ExecuteBatchAsync(
            (batch, token) => new Run<TRequest>(import, services, json, batch, token).ExecuteAsync(rows, dryRun),
            static answer => answer is { DryRun: false, Errors.Count: 0 },
            cancellationToken).ConfigureAwait(false);

        // Nothing was kept, but the claim of an Idempotency-Key still has to be saved so that this answer can be stored.
        if (!dryRun && response.Errors.Count > 0)
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return response;
    }

    private sealed class Row<TRequest>
        where TRequest : class
    {
        public JsonObject Values { get; } = new(new JsonNodeOptions { PropertyNameCaseInsensitive = true });

        // The text a reference is given by, per reference.
        public Dictionary<ImportReference, string> Texts { get; } = [];

        public List<(string? Field, string Code, IReadOnlyDictionary<string, object?>? Arguments)> Errors { get; } = [];

        public TRequest? Request { get; set; }

        public bool Skipped { get; set; }

        public bool Repeated { get; set; }

        public void Add(string? field, string code, IReadOnlyDictionary<string, object?>? arguments = null) => Errors.Add((field, code, arguments));

        public void Repeat(string field)
        {
            if (!Repeated)
            {
                Repeated = true;
                Add(field, Duplicate);
            }
        }
    }

    // One attempt: a batch that is repeated starts with a new one.
    private sealed class Run<TRequest>(ImportAction<TRequest> import, IServiceProvider services, JsonSerializerOptions json, IUnitOfWorkBatch batch, CancellationToken cancellationToken)
        where TRequest : class
    {
        private readonly JsonTypeInfo _type = json.GetTypeInfo(typeof(TRequest));

        // The record that a row created or was skipped for, so that a later row with the same key, compared as the database compares it, is seen as its repetition.
        private readonly Dictionary<object, Row<TRequest>> _records = [];

        public async Task<ImportResponse> ExecuteAsync(IReadOnlyList<JsonElement> source, bool dryRun)
        {
            var rows = source.Select(Read).ToList();
            foreach (var reference in import.References.Where(static r => !r.SelfReference))
            {
                await ResolveAsync(reference, [.. rows.Where(r => r.Texts.ContainsKey(reference))]).ConfigureAwait(false);
            }

            foreach (var row in rows.Where(static r => r.Errors.Count == 0))
            {
                Bind(row);
            }

            MarkRepeatedKeys(rows);
            foreach (var row in rows)
            {
                if (row.Request is not null)
                {
                    await RunAsync(row).ConfigureAwait(false);
                }
            }

            var errors = rows.SelectMany(static (row, i) => row.Errors.Select(e => new ImportRowError(i + 1, e.Field, e.Code) { Arguments = e.Arguments })).ToList();
            var right = rows.Count(static r => r.Errors.Count == 0 && !r.Skipped);
            var skipped = rows.Count(static r => r.Errors.Count == 0 && r.Skipped);
            var created = errors.Count == 0 ? right : 0;
            if (!dryRun && errors.Count == 0)
            {
                services.GetRequiredService<IAuditTrail>().RecordImport(import.Module, import.Entity, created);
                await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            var truncated = errors.Count > MaxErrors;
            return new ImportResponse(dryRun, dryRun ? right : null, dryRun ? null : created, skipped, truncated ? errors[..MaxErrors] : errors, truncated);
        }

        // The properties of the row under the names of the create request; what the request does not declare is an error, never ignored.
        private Row<TRequest> Read(JsonElement source)
        {
            var row = new Row<TRequest>();
            var properties = source.EnumerateObject().ToList();
            // A property that the row holds more than once, however it is spelled, has no value to take: one error, on the spelling used last.
            var repeated = properties.GroupBy(static p => p.Name, StringComparer.OrdinalIgnoreCase).Where(static g => g.Count() > 1).ToDictionary(static g => g.Key, static g => g.Last().Name, StringComparer.OrdinalIgnoreCase);
            foreach (var name in repeated.Values)
            {
                row.Add(name, Invalid);
            }

            foreach (var property in properties.Where(p => !repeated.ContainsKey(p.Name)))
            {
                if (import.References.FirstOrDefault(r => Same(r.TextProperty, property.Name)) is { } reference)
                {
                    // A blank text names nothing: it is the same as leaving the property out, so a required link is reported as missing.
                    if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString()!.Trim() is { Length: > 0 } text)
                    {
                        row.Texts[reference] = text;
                    }
                    else if (property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    {
                        row.Add(reference.TextProperty, Invalid);
                    }
                }
                else if (!_type.Properties.Any(p => Same(p.Name, property.Name)) || import.SecretProperties.Any(s => Same(s, property.Name)))
                {
                    row.Add(property.Name, UnknownValue);
                }
                else
                {
                    row.Values[_type.Properties.First(p => Same(p.Name, property.Name)).Name] = property.Value.ValueKind == JsonValueKind.Null ? null : JsonSerializer.SerializeToNode(property.Value, json);
                }
            }

            foreach (var reference in row.Texts.Keys.Where(r => row.Values[r.IdProperty] is not null).ToList())
            {
                row.Add(reference.TextProperty, Invalid);
                row.Texts.Remove(reference);
            }

            return row;
        }

        // One question to the database for all the texts given.
        private async Task ResolveAsync(ImportReference reference, IReadOnlyList<Row<TRequest>> rows)
        {
            if (rows.Count == 0)
            {
                return;
            }

            var names = rows.Select(r => Normal(r.Texts[reference])).Distinct(StringComparer.Ordinal).ToList();
            var found = (await reference.Find(services, names, cancellationToken).ConfigureAwait(false)).ToLookup(static m => Normal(m.Name), static m => m.Id, StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var ids = found[Normal(row.Texts[reference])].Distinct().ToList();
                if (ids.Count == 1)
                {
                    row.Values[reference.IdProperty] = JsonSerializer.SerializeToNode(ids[0], ids[0].GetType(), json);
                }
                else
                {
                    row.Add(reference.TextProperty, ids.Count == 0 ? UnknownValue : "Eolent.Validation.Ambiguous");
                }
            }
        }

        private void Bind(Row<TRequest> row)
        {
            var missing = _type.Properties.Where(p => p.IsRequired && !row.Values.ContainsKey(p.Name) && !row.Texts.Keys.Any(r => Same(r.IdProperty, p.Name))).ToList();
            if (missing.Count > 0)
            {
                missing.ForEach(p => row.Add(p.Name, "Eolent.Validation.Required"));
                return;
            }

            try
            {
                row.Request = row.Values.Deserialize<TRequest>(json);
            }
            catch (JsonException exception)
            {
                var item = ProblemDetailsMiddleware.UnreadableBody(exception);
                row.Add(Property(row, item.BodyPath), item.BodyPath is null ? Invalid : item.Code);
            }
        }

        // Rows whose keys are equal as they stand are the same under any unique rule; keys that only the database takes as equal are found while the rows run.
        private void MarkRepeatedKeys(IReadOnlyList<Row<TRequest>> rows)
        {
            if (import.Key is not { } key)
            {
                return;
            }

            var groups = rows.Where(static r => r.Request is not null)
                .Select(r => (Row: r, Key: key.Of(r.Request!), Parent: string.Join('\n', r.Texts.Where(static t => t.Key.SelfReference).Select(static t => Normal(t.Value)))))
                .Where(static r => r.Key is not null)
                .GroupBy(static r => (r.Key, r.Parent), static r => r.Row);
            foreach (var row in groups.Where(static g => g.Count() > 1).SelectMany(static g => g))
            {
                row.Repeat(key.Property);
            }
        }

        private async Task RunAsync(Row<TRequest> row)
        {
            try
            {
                await batch.RunAsync(
                    async token =>
                    {
                        foreach (var reference in row.Texts.Keys.Where(static r => r.SelfReference).ToList())
                        {
                            var before = row.Errors.Count;
                            await ResolveAsync(reference, [row]).ConfigureAwait(false);
                            if (row.Errors.Count > before)
                            {
                                return;
                            }

                            row.Request = row.Values.Deserialize<TRequest>(json);
                        }

                        var request = row.Request!;
                        import.Validate(request);
                        if (row.Repeated)
                        {
                            return;
                        }

                        if (import.Key is { } key && await key.Find(services, request, token).ConfigureAwait(false) is { } existing)
                        {
                            if (_records.TryGetValue(existing, out var earlier))
                            {
                                earlier.Repeat(key.Property);
                                row.Repeat(key.Property);
                            }
                            else
                            {
                                _records[existing] = row;
                                row.Skipped = true;
                            }

                            return;
                        }

                        var id = await import.Create(services, request, token).ConfigureAwait(false);
                        _records[id] = row;
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (EolentValidationException exception)
            {
                foreach (var item in exception.Items)
                {
                    row.Add(Property(row, item.BodyPath), item.Code, item.Arguments);
                }
            }
            catch (UniqueViolationException)
            {
                row.Add(null, Duplicate);
            }
            catch (EolentException exception) when (exception.Status is >= 400 and < 500 && exception is not ConcurrencyConflictException)
            {
                row.Add(null, exception.Code, exception.Arguments);
            }
        }

        // The property of the row that a JSON Pointer of the create request is about: its first segment, and the text property when the row named the record by it.
        private static string? Property(Row<TRequest> row, string? pointer)
        {
            if (pointer is not ['/', ..])
            {
                return null;
            }

            var name = pointer[1..].Split('/')[0].Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            return row.Texts.Keys.FirstOrDefault(r => Same(r.IdProperty, name))?.TextProperty ?? name;
        }

        private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

#pragma warning disable CA1308 // The database compares the lower-cased name (spec/import.md section 4).
        private static string Normal(string text) => text.Trim().ToLowerInvariant();
#pragma warning restore CA1308
    }
}

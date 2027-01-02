using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Loading;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Errors;

/// <summary>The record that a warning is about: the audit entry of the record lists a warning that was passed, and the key of a warning about a record that exists names it.</summary>
/// <param name="Id">The id of the record.</param>
/// <param name="Exists">Whether the record was there before this request. A record that is being created has another id on every request, so its id is not part of the key.</param>
public readonly record struct WarningRecord(Guid Id, bool Exists)
{
    /// <summary>A record that this request creates.</summary>
    public static WarningRecord New(Guid id) => new(id, false);

    /// <summary>A record that this request changes, deletes or acts on.</summary>
    public static WarningRecord Existing(Guid id) => new(id, true);
}

/// <summary>
/// The confirmation keys of the current call (spec/warnings.md): the authorization middleware sets them from <c>Eolent-Confirm</c>. Outside a call that set them, in a job for example, nobody can confirm and a
/// warning is an error. A module that calls another one in the same process passes the keys with <see cref="Use"/>.
/// </summary>
public static class AmbientConfirmation
{
    /// <summary>The header with the keys, comma-separated.</summary>
    public const string Header = "Eolent-Confirm";

    private static readonly AsyncLocal<IReadOnlyCollection<string>?> Value = new();

    /// <summary>The keys of the current call, or null when nothing can be confirmed here.</summary>
    public static IReadOnlyCollection<string>? Keys => Value.Value;

    /// <summary>Makes <paramref name="keys"/> current until the returned object is disposed; null when nothing can be confirmed, as for a message from another system.</summary>
    public static IDisposable Use(IReadOnlyCollection<string>? keys)
    {
        var previous = Value.Value;
        Value.Value = keys;
        return new Restore(previous);
    }

    /// <summary>The keys of the values of the header. An empty header gives no key.</summary>
    public static IReadOnlyCollection<string> Parse(IEnumerable<string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return values.SelectMany(static v => (v ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToHashSet(StringComparer.Ordinal);
    }

    private sealed class Restore(IReadOnlyCollection<string>? previous) : IDisposable
    {
        public void Dispose() => Value.Value = previous;
    }
}

/// <summary>The warnings of the rules of a module (spec/warnings.md): refusals that a person may confirm.</summary>
public interface IWarnings
{
    /// <summary>
    /// A rule found what <paramref name="code"/> warns about. Nothing is added when the caller sent the key of this warning; otherwise an item is added to <paramref name="problems"/>, with a key when the caller may
    /// confirm it here and without one (an error) when not. Call it inside the transaction of the change, on every attempt.
    /// </summary>
    /// <param name="problems">The violations of the request.</param>
    /// <param name="record">The record that the request is about.</param>
    /// <param name="code">An error code that the manifest declares with <c>warning: true</c>.</param>
    /// <param name="facts">What the rule looked at: the values and ids that decide the warning, never a time or anything that differs on a repeat. Lines need facts that tell them apart.</param>
    /// <param name="bodyPointer">The JSON Pointer of the value in the request body, or null.</param>
    /// <param name="arguments">The named arguments of the item's message.</param>
    /// <param name="cancellationToken">Cancels the permission check.</param>
    Task AddAsync(ICollection<ValidationItem> problems, WarningRecord record, string code, IReadOnlyList<object?> facts, string? bodyPointer = null, IReadOnlyDictionary<string, object?>? arguments = null, CancellationToken cancellationToken = default);
}

/// <summary>The warnings of one unit of work, and which of them were passed (for the audit entry of the record).</summary>
public sealed class Warnings : IWarnings
{
    private readonly IServiceProvider _services;
    private readonly Dictionary<string, SortedSet<string>> _passed = new(StringComparer.Ordinal);

    /// <summary>Creates the service.</summary>
    public Warnings(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    /// <inheritdoc />
    public async Task AddAsync(ICollection<ValidationItem> problems, WarningRecord record, string code, IReadOnlyList<object?> facts, string? bodyPointer = null, IReadOnlyDictionary<string, object?>? arguments = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(problems);
        ArgumentException.ThrowIfNullOrEmpty(code);
        ArgumentNullException.ThrowIfNull(facts);
        var declared = _services.GetRequiredService<IModuleCatalog>().Manifests.SelectMany(static m => m.Errors).FirstOrDefault(e => e.Code == code);
        if (declared is not { Warning: true })
        {
            throw new InvalidOperationException($"\"{code}\" is not declared as a warning: its entry in \"errors\" of the manifest needs \"warning\": true.");
        }

        // Nothing is confirmed in bulk (spec/warnings.md section 6): in a batch, a load or a call that nobody can confirm, the warning is an error.
        string? key = null;
        if (AmbientConfirmation.Keys is { } sent && !LoadScope.IsActive && _services.GetService<IUnitOfWork>() is not { InBatch: true } && await MayConfirmAsync(declared.Permission, cancellationToken).ConfigureAwait(false))
        {
            key = Key(code, record, facts);
            if (sent.Contains(key))
            {
                var id = record.Id.ToString("D");
                if (!_passed.TryGetValue(id, out var codes))
                {
                    _passed[id] = codes = new SortedSet<string>(StringComparer.Ordinal);
                }

                codes.Add(code);
                return;
            }
        }

        problems.Add(new ValidationItem(code, bodyPointer, null, arguments) { Confirm = key });
    }

    // The codes passed for a record, once: the first audit entry of the record takes them.
    internal IReadOnlyCollection<string> Take(string recordId) => _passed.Remove(recordId, out var codes) ? codes : [];

    // A repeated attempt asks its rules again.
    internal void Forget() => _passed.Clear();

    private async Task<bool> MayConfirmAsync(string? permission, CancellationToken cancellationToken)
        => permission is null
            || (_services.GetService<ICallerAccessor>()?.Current is { } caller && await _services.GetRequiredService<IPermissionChecker>().HasAsync(caller, permission, cancellationToken).ConfigureAwait(false));

    private static string Key(string code, WarningRecord record, IReadOnlyList<object?> facts)
    {
        // 10, 10.0 and 10.00 are the same fact: a value read from the database need not have the scale of the one that was typed.
        var seen = new List<object?> { code, record.Exists ? record.Id : null };
        seen.AddRange(facts.Select(static f => f is decimal number ? number.ToString("0.############################", CultureInfo.InvariantCulture) : f));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(seen)));
        return Convert.ToBase64String(hash, 0, 24).Replace('+', '-').Replace('/', '_');
    }
}

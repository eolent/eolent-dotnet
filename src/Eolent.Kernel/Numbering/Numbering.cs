using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Kernel.Numbering;

/// <summary>
/// An entity that gets a number from a gap-free sequence when it is saved (an invoice number, an order number). The entity asks for a number by exposing the key of the sequence; the data layer takes the next counter of that sequence
/// inside the transaction that saves the entity and calls <see cref="AssignNumber"/>. If the save fails, the counter is not used: the sequence has no gaps from failed saves.
/// </summary>
public interface IRequiresNumber
{
    /// <summary>
    /// The key of the sequence the entity takes its number from, for example <c>invoicing.invoice:&lt;organisationId&gt;:2026</c> (a module puts into the key everything that makes a separate series: the issuer, the document type, the year when the series restarts every year).
    /// Not null while the entity is waiting for a number; <see cref="AssignNumber"/> must set it to null (or to a key for the next number it will need). The sequence must exist (<see cref="ISequenceAdmin.EnsureAsync"/>).
    /// </summary>
    string? NumberSequenceKey { get; }

    /// <summary>Receives the counter: the entity builds its number from it (padding, year, prefix are the module's decision) and clears <see cref="NumberSequenceKey"/>. Called inside the transaction of the save, once per attempt.</summary>
    void AssignNumber(long counter);
}

/// <summary>Creates and inspects sequences. The sequences of a module are created when what owns them is created (an invoicing organisation gets its series), in the same unit of work.</summary>
public interface ISequenceAdmin
{
    /// <summary>Creates the sequence for the current tenant if it does not exist; the first counter it hands out is <paramref name="first"/>. On PostgreSQL and SQL Server the row is inserted at once, and only when it is not there, so two requests that create the same sequence at the same moment both succeed; elsewhere the row is saved by the next commit. Does nothing, and does not change the counter, when the sequence exists.</summary>
    Task EnsureAsync(string key, long first, CancellationToken cancellationToken);

    /// <summary>The counter that was handed out last, or null if the sequence does not exist or nothing was handed out yet. Informational: another request may take the next one at any moment.</summary>
    Task<long?> LastAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Raises the series of the current tenant so that the next counter is above <paramref name="last"/>, and creates it when it does not exist. A series is never lowered. It is what a load of old records, which
    /// keep their numbers, does with the highest of them (spec/load.md section 9.5).
    /// </summary>
    Task RaiseAsync(string key, long last, CancellationToken cancellationToken)
        => throw new NotSupportedException("This store of series cannot raise one.");
}

/// <summary>Limits of sequence keys.</summary>
public static class SequenceLimits
{
    /// <summary>The longest key.</summary>
    public const int MaxKeyLength = 200;

    /// <summary>
    /// A key is lower-case letters, digits and the characters <c>. : _ / -</c> only (a module puts ids as lower-case <c>Guid</c> text and the year in it). Keys are compared exactly the same way on every database: PostgreSQL compares text case-sensitively and SQL Server
    /// case-insensitively and ignoring trailing spaces by default, so a key that could differ only by case or by trailing spaces would be one series on one database and two on the other.
    /// </summary>
    public static bool IsValidKey(string? key) => key is { Length: > 0 and <= MaxKeyLength } && key.All(static c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or ':' or '_' or '/' or '-');

    /// <summary>Throws when the key is not valid (see <see cref="IsValidKey"/>).</summary>
    public static void ValidateKey(string? key)
    {
        if (!IsValidKey(key))
        {
            throw new ArgumentException($"'{key}' is not a sequence key: 1 to {MaxKeyLength} characters, lower-case letters, digits and . : _ / - only.", nameof(key));
        }
    }
}

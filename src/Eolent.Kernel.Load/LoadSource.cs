using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Kernel.Load;

/// <summary>An old system that is read and never written (spec/load.md section 4).</summary>
public interface ILoadSource
{
    /// <summary>Opens the one snapshot of a run.</summary>
    Task<ILoadSnapshot> OpenAsync(CancellationToken cancellationToken);
}

/// <summary>The old system as it was at one moment.</summary>
public interface ILoadSnapshot : IAsyncDisposable
{
    /// <summary>When the snapshot was taken.</summary>
    DateTimeOffset ReadAt { get; }

    /// <summary>Whether the user of the source can write one of the tables; the run says so. False when there is no such notion.</summary>
    Task<bool> CanWriteAsync(IReadOnlyList<string> tables, CancellationToken cancellationToken);

    /// <summary>
    /// The rows that <paramref name="read"/> names, in ascending order of its key, one at a time. Each holds one value per column of <see cref="LoadRead.Columns"/>, null for none, and
    /// <see cref="LoadBadValue.Instance"/> for a value the reader cannot give truthfully.
    /// </summary>
    IAsyncEnumerable<object?[]> ReadAsync(LoadRead read, CancellationToken cancellationToken);
}

/// <summary>A value of the old database that cannot be read as it is, such as a number beyond the range of a decimal: the row that uses it is rejected.</summary>
public sealed class LoadBadValue
{
    private LoadBadValue()
    {
    }

    /// <summary>The one value.</summary>
    public static LoadBadValue Instance { get; } = new();
}

/// <summary>A column of the table of an entry, or of one of its joins.</summary>
/// <param name="Join">The position of the join in <see cref="LoadRead.Joins"/>; null for the table of the entry.</param>
/// <param name="Name">The column.</param>
public sealed record LoadColumn(int? Join, string Name);

/// <summary>A further table of the same record.</summary>
/// <param name="Table">The table.</param>
/// <param name="Column">Its column.</param>
/// <param name="Of">The column of the table of the entry that it equals.</param>
public sealed record LoadJoin(string Table, string Column, string Of);

/// <summary>What one entry of a mapping reads.</summary>
public sealed class LoadRead
{
    /// <summary>The table of the entry.</summary>
    public required string From { get; init; }

    /// <summary>One SELECT that is read in place of <see cref="From"/>.</summary>
    public string? Query { get; init; }

    /// <summary>The joined tables.</summary>
    public IReadOnlyList<LoadJoin> Joins { get; init; } = [];

    /// <summary>The columns to read; the key columns are the first <see cref="KeyLength"/>.</summary>
    public required IReadOnlyList<LoadColumn> Columns { get; init; }

    /// <summary>How many of <see cref="Columns"/> are the key.</summary>
    public required int KeyLength { get; init; }

    /// <summary>Whether a column of the result of <see cref="Query"/> must never be read.</summary>
    public required Func<string, bool> IsSecret { get; init; }
}

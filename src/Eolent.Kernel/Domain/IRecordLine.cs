using System;

namespace Eolent.Kernel.Domain;

/// <summary>
/// A line of a record, such as an order line (spec/lines.md, hub ADR 0046). The manifest entity says <c>linesOf</c>, and the class has, besides these two, the id of its record in a
/// <see cref="Guid"/> property named after the parent entity (<c>OrderId</c>). A line is written only through its record: the data layer moves the record's version when a line changes,
/// hides the lines of a record that the caller does not see and removes them when the record is removed for good.
/// </summary>
public interface IRecordLine
{
    /// <summary>The line's own id.</summary>
    Guid Id { get; }

    /// <summary>The place of the line in the record, counted from 0. The order of the lines is kept.</summary>
    int Position { get; set; }
}

using System;

namespace Eolent.Kernel.Domain;

/// <summary>
/// An entity whose manifest sets <c>softDelete</c> (hub ADR 0039, spec/soft-delete.md): deleting it sets <see cref="IsDeleted"/> and stamps <see cref="DeletedAt"/> and <see cref="DeletedBy"/> instead of removing the row.
/// The data layer hides a deleted row from every query (the <c>SoftDelete</c> query filter) and converts an ordinary <c>Remove</c> into this flag, so module code does nothing for it.
/// The audit log records the flip of <see cref="IsDeleted"/> from false to true as a <c>delete</c> and from true to false as a <c>restore</c> (spec/audit.md section 5); a purge is a <c>delete</c> with the action <c>purge</c>.
/// </summary>
public interface ISoftDeletable
{
    /// <summary>True when the entity is deleted.</summary>
    bool IsDeleted { get; set; }

    /// <summary>When the entity was deleted; null while it is not. Set by the data layer.</summary>
    DateTimeOffset? DeletedAt { get; set; }

    /// <summary>The person who deleted it; null while it is not deleted and for a deletion with no person (the system, a job). Set by the data layer.</summary>
    Guid? DeletedBy { get; set; }
}

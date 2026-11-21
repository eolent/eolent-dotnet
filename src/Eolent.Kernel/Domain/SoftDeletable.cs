namespace Eolent.Kernel.Domain;

/// <summary>
/// An entity whose manifest sets <c>softDelete</c>: deleting it sets <see cref="IsDeleted"/> instead of removing the row. The audit log records the change of this flag from
/// false to true as a <c>delete</c> and from true to false as a <c>restore</c> (spec/audit.md section 5). Hiding deleted rows from queries is not done by the kernel yet.
/// </summary>
public interface ISoftDeletable
{
    /// <summary>True when the entity is deleted.</summary>
    bool IsDeleted { get; set; }
}

namespace Eolent.Kernel.Domain;

/// <summary>
/// A row that is written once and never changed or removed by application code, like an audit entry (spec/audit.md section 7). The data layer refuses to save a changed or deleted
/// row of such a type. Removal at the end of a retention period is a separate, explicit path of the owning module.
/// </summary>
public interface IAppendOnly
{
}

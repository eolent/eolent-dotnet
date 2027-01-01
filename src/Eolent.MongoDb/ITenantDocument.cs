using System;
using Eolent.Kernel.Tenants;

namespace Eolent.MongoDb;

/// <summary>
/// A document that a tenant collection holds (spec/mongodb.md section 2). The collection writes <see cref="ITenantScoped.TenantId"/> from the current tenant, as the field
/// <c>tenantId</c>; do not map it to another name. <see cref="Id"/> is stored as <c>_id</c>; the collection gives one when it is empty.
/// </summary>
public interface ITenantDocument : ITenantScoped
{
    /// <summary>The document's id.</summary>
    Guid Id { get; set; }
}

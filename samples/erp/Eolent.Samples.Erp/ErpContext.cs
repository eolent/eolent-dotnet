using System.Collections.Generic;
using Eolent.Kernel.Data;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Samples.Erp;

/// <summary>The application's context: it has no entity of its own; the modules add theirs through their models (Parties, Invoicing, audit, the outbox).</summary>
internal sealed class ErpContext(DbContextOptions<ErpContext> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
    : EolentDbContext(options, tenant, catalog, models);

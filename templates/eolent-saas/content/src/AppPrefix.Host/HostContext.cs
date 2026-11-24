using System.Collections.Generic;
using Eolent.Kernel.Data;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;

namespace AppPrefix.Host;

/// <summary>The application's database context: it applies the models of the installed modules (each module ships its model, the application owns the migrations).</summary>
internal sealed class HostContext(DbContextOptions<HostContext> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
    : EolentDbContext(options, tenant, catalog, models);

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Versioning;

namespace Eolent.Kernel.Manifests;

/// <summary>
/// The rules for one manifest that JSON Schema cannot express: naming prefixes, references between sections
/// and consistency of tenancy and risk. Mirrors <c>scripts/manifest-checks.mjs</c> in the hub, plus the event
/// naming rule of spec/events.md, and the refusal of <c>auditReads</c> that spec/audit.md requires of an
/// implementation that does not support it.
/// </summary>
internal static class ManifestChecks
{
    public static IReadOnlyList<string> Check(ModuleManifest manifest, ManifestOptions options)
    {
        var problems = new List<string>();
        var prefix = PascalModule(manifest.Name) + ".";
        var idPrefix = CamelModule(manifest.Name);
        var permissions = manifest.Permissions.GroupBy(static p => p.Name).ToDictionary(static g => g.Key, static g => g.First());
        var features = manifest.Features.GroupBy(static f => f.Name).ToDictionary(static g => g.Key, static g => g.First());
        var entities = manifest.Entities.GroupBy(static e => e.Name).ToDictionary(static g => g.Key, static g => g.First());

        if (manifest.ManifestVersion != ManifestOptions.SupportedManifestVersion)
        {
            problems.Add($"manifest version \"{manifest.ManifestVersion}\" is not supported (this kernel reads {ManifestOptions.SupportedManifestVersion})");
        }

        if (manifest.Name == "eolent" || manifest.Name.StartsWith("eolent.", StringComparison.Ordinal))
        {
            problems.Add($"module name \"{manifest.Name}\" uses the reserved namespace \"eolent\"");
        }

        if (!SemanticVersions.IsValid(manifest.Version))
        {
            problems.Add($"version \"{manifest.Version}\" is not a Semantic Versioning 2.0.0 version");
        }

        CheckPrefix(problems, "permission", manifest.Permissions.Select(static p => p.Name), prefix);
        CheckPrefix(problems, "feature", manifest.Features.Select(static f => f.Name), prefix);
        CheckPrefix(problems, "setting", manifest.Settings.Select(static s => s.Name), prefix);
        foreach (var error in manifest.Errors)
        {
            if (error.Code == "Eolent" || error.Code.StartsWith("Eolent.", StringComparison.Ordinal))
            {
                problems.Add($"error code \"{error.Code}\" uses the reserved namespace \"Eolent\"");
            }
            else if (!error.Code.StartsWith(prefix, StringComparison.Ordinal))
            {
                problems.Add($"error code \"{error.Code}\" must start with \"{prefix}\"");
            }

            if (error.Warning && error.Status != 400)
            {
                problems.Add($"error code \"{error.Code}\" is a warning, so its status is 400");
            }

            if (error.Permission is { } confirm)
            {
                if (!error.Warning)
                {
                    problems.Add($"error code \"{error.Code}\" has a permission but is not a warning");
                }
                else if (!permissions.TryGetValue(confirm, out var declared))
                {
                    problems.Add($"error code \"{error.Code}\" names undeclared permission \"{confirm}\"");
                }
                else if (declared.Scope != PermissionScope.Tenant)
                {
                    problems.Add($"error code \"{error.Code}\" names permission \"{confirm}\", which is not of scope tenant");
                }
            }
        }

        foreach (var entity in manifest.Entities.Where(static e => e.TranslatedProperties.Count > 0))
        {
            // spec/content-languages.md section 1. That a property is not a key, a code or an enumeration is checked where the entity is registered (AddTranslations), which knows its type.
            foreach (var property in entity.TranslatedProperties.Where(p => AuditRedaction.IsSecret(p, entity.SensitiveProperties)))
            {
                problems.Add($"entity \"{entity.Name}\" lists \"{property}\" in translatedProperties, which is secret or sensitive");
            }

            if (manifest.Name != "localization" && !manifest.Dependencies.Any(static d => d.Name == "localization"))
            {
                problems.Add($"entity \"{entity.Name}\" has translatedProperties, so the module must depend on \"localization\"");
            }
        }

        foreach (var entity in manifest.Entities.Where(static e => e.RecordAccess is not null))
        {
            var access = entity.RecordAccess!;
            if (entity.Tenancy != Tenancy.TenantScoped)
            {
                problems.Add($"entity \"{entity.Name}\" has recordAccess but is not tenantScoped");
            }

            if (access.ReadAll == access.WriteAll)
            {
                problems.Add($"entity \"{entity.Name}\" uses \"{access.ReadAll}\" for both readAll and writeAll");
            }

            foreach (var (key, name) in new[] { ("readAll", access.ReadAll), ("writeAll", access.WriteAll) })
            {
                if (!permissions.TryGetValue(name, out var permission))
                {
                    problems.Add($"entity \"{entity.Name}\" recordAccess.{key} names undeclared permission \"{name}\"");
                }
                else if (permission.Scope != PermissionScope.Tenant)
                {
                    problems.Add($"entity \"{entity.Name}\" recordAccess.{key} \"{name}\" must be a tenant permission");
                }
            }
        }

        foreach (var entity in manifest.Entities.Where(static e => e.Import))
        {
            CheckImport(problems, manifest, entity, permissions, prefix);
        }

        foreach (var entity in manifest.Entities.Where(static e => e.PublicImages))
        {
            CheckPublicImages(problems, manifest, entity, permissions, prefix);
        }

        foreach (var entity in manifest.Entities.Where(static e => e.History))
        {
            CheckHistory(problems, manifest, entity, permissions, prefix);
        }

        CheckLines(problems, manifest);
        CheckBulk(problems, manifest, prefix);

        CheckDuplicates(problems, "permission", manifest.Permissions.Select(static p => p.Name));
        CheckDuplicates(problems, "feature", manifest.Features.Select(static f => f.Name));
        CheckDuplicates(problems, "setting", manifest.Settings.Select(static s => s.Name));
        CheckDuplicates(problems, "entity", manifest.Entities.Select(static e => e.Name));
        CheckDuplicates(problems, "event", manifest.Events.Select(static e => e.Name + " " + e.Direction));
        CheckDuplicates(problems, "error code", manifest.Errors.Select(static e => e.Code));
        CheckDuplicates(problems, "operationId", manifest.Operations.Select(static o => o.OperationId));
        CheckDuplicates(problems, "method and path", manifest.Operations.Select(static o => o.Method + " " + o.Path));
        CheckDuplicates(problems, "agent tool", manifest.AgentTools.Select(static t => t.Operation));
        CheckPrefix(problems, "job", manifest.Jobs.Select(static j => j.Name), prefix);
        CheckDuplicates(problems, "job", manifest.Jobs.Select(static j => j.Name));
        foreach (var job in manifest.Jobs)
        {
            CheckJob(problems, job, permissions);
        }

        foreach (var feature in manifest.Features)
        {
            if (feature.ValueType == ManifestValueType.Secret)
            {
                problems.Add($"feature \"{feature.Name}\" has the valueType \"secret\", which only a setting may have");
                continue;
            }

            CheckDefault(problems, "feature", feature.Name, feature.ValueType, feature.Default);
        }

        foreach (var setting in manifest.Settings)
        {
            if (setting.ValueType == ManifestValueType.Secret)
            {
                // spec/settings.md section 2: a secret is set by an operator, never per user, and has no default that a manifest would publish.
                if (setting.Default is not null)
                {
                    problems.Add($"setting \"{setting.Name}\" is a secret and must not have a default");
                }

                if (setting.Scope == SettingScope.User)
                {
                    problems.Add($"setting \"{setting.Name}\" is a secret and must have the scope \"global\" or \"tenant\", not \"user\"");
                }

                continue;
            }

            CheckDefault(problems, "setting", setting.Name, setting.ValueType, setting.Default);
        }

        foreach (var permission in manifest.Permissions)
        {
            // The Everyone role holds tenant permissions that the spec lists (spec/permissions.md section 2).
            if (permission.HeldByEveryone && permission.Scope != PermissionScope.Tenant)
            {
                problems.Add($"permission \"{permission.Name}\" is held by everyone but has scope \"host\"; only a tenant permission can be");
            }

            if (permission.HeldByEveryone && !options.EveryonePermissionList.Contains(permission.Name))
            {
                problems.Add($"permission \"{permission.Name}\" is held by everyone but is not on the list in spec/permissions.md section 2");
            }

            if (permission.Parent is not null && !permissions.ContainsKey(permission.Parent))
            {
                problems.Add($"permission \"{permission.Name}\" has undeclared parent \"{permission.Parent}\"");
            }

            var seen = new HashSet<string> { permission.Name };
            for (var ancestor = permission.Parent; ancestor is not null && permissions.TryGetValue(ancestor, out var parent); ancestor = parent.Parent)
            {
                if (!seen.Add(ancestor))
                {
                    // Report only permissions on the cycle itself, not those that merely lead into it.
                    if (ancestor == permission.Name)
                    {
                        problems.Add($"permission \"{permission.Name}\" has a cyclic parent chain");
                    }

                    break;
                }
            }
        }

        var operations = manifest.Operations.GroupBy(static o => o.OperationId).ToDictionary(static g => g.Key, static g => g.First());
        foreach (var operation in manifest.Operations)
        {
            if (!Regex.IsMatch(operation.OperationId, "^" + Regex.Escape(idPrefix) + "[A-Z]", RegexOptions.CultureInvariant))
            {
                problems.Add($"operationId \"{operation.OperationId}\" must start with \"{idPrefix}\" followed by a capital letter");
            }

            if (operation.Permission is not null && !permissions.ContainsKey(operation.Permission))
            {
                problems.Add($"operation \"{operation.OperationId}\" names undeclared permission \"{operation.Permission}\"");
            }

            if (operation.Feature is not null)
            {
                if (!features.TryGetValue(operation.Feature, out var feature))
                {
                    problems.Add($"operation \"{operation.OperationId}\" names undeclared feature \"{operation.Feature}\"");
                }
                else if (feature.ValueType != ManifestValueType.Boolean)
                {
                    problems.Add($"operation \"{operation.OperationId}\" names feature \"{operation.Feature}\" that is not boolean");
                }

                if (operation.Tenancy != Tenancy.TenantScoped)
                {
                    problems.Add($"operation \"{operation.OperationId}\" has a feature but is not tenantScoped");
                }
            }

            if (operation.Entity is not null)
            {
                if (!entities.TryGetValue(operation.Entity, out var entity))
                {
                    problems.Add($"operation \"{operation.OperationId}\" names undeclared entity \"{operation.Entity}\"");
                }
                else if ((entity.Tenancy == Tenancy.BoundTenant ? Tenancy.TenantScoped : entity.Tenancy) != operation.Tenancy)
                {
                    problems.Add($"operation \"{operation.OperationId}\" has tenancy \"{Name(operation.Tenancy)}\" but its entity \"{operation.Entity}\" has \"{Name(entity.Tenancy)}\"");
                }
                else if (entity.Tenancy == Tenancy.BoundTenant && operation.Method != "GET" && operation.Permission is { } held
                    && manifest.Permissions.Any(p => p.Name == held && p.HeldByEveryone))
                {
                    // Spec/permissions.md section 2: the role Everyone is held in every tenant, and only the bound tenant may change these rows.
                    problems.Add($"operation \"{operation.OperationId}\" writes boundTenant entity \"{operation.Entity}\" but its permission \"{held}\" is held by everyone");
                }
            }
        }

        // A permission is checked by its name alone, and one that creates boundTenant rows passes no check outside the bound tenant. Shared with an operation of another entity, or of none, it would take that one away too.
        foreach (var (create, permission) in BoundCreatePermissions.Creates(manifest))
        {
            foreach (var other in manifest.Operations.Where(o => o.Permission == permission
                && (o.Entity is null || (entities.TryGetValue(o.Entity, out var its) && its.Tenancy != Tenancy.BoundTenant))))
            {
                var of = other.Entity is null ? "" : $" of entity \"{other.Entity}\"";
                problems.Add($"operation \"{other.OperationId}\"{of} has the permission \"{permission}\" of \"{create.OperationId}\", which creates boundTenant rows and passes only in the bound tenant: give it a permission of its own");
            }
        }

        foreach (var tool in manifest.AgentTools)
        {
            if (!operations.TryGetValue(tool.Operation, out var operation))
            {
                problems.Add($"agent tool names undeclared operation \"{tool.Operation}\"");
            }
            else if (operation.Method != "GET" && tool.Risk == AgentToolRisk.Low)
            {
                problems.Add($"agent tool \"{tool.Operation}\" changes data and cannot have risk \"low\"");
            }
            else if (operation.Method == "DELETE" && tool.Risk != AgentToolRisk.High)
            {
                problems.Add($"agent tool \"{tool.Operation}\" deletes data and must have risk \"high\"");
            }
        }

        // TODO(D9): permission scope (host or tenant) is not checked here. Plan item D9 (permissions) enforces that a host
        // permission is never added to a tenant role (spec/permissions.md section 3).
        foreach (var entity in manifest.Entities)
        {
            if (entity.AuditReads && !options.SupportsAuditReads)
            {
                problems.Add($"entity \"{entity.Name}\" sets auditReads, which this host does not support (spec/audit.md: refuse to load, so data is never believed to be audited when it is not). Remove auditReads and record the reads that matter yourself, as audit actions: IAuditTrail.RecordAction(module, entity, id, action) in the handler, and call IUnitOfWork.CommitAsync even though a read changes nothing: an action that is never committed is dropped without a warning.");
            }
        }

        foreach (var published in manifest.Events.Where(static e => e.Direction == EventDirection.Publishes))
        {
            if (!published.Name.StartsWith(manifest.Name + ".", StringComparison.Ordinal))
            {
                problems.Add($"event \"{published.Name}\" is published by \"{manifest.Name}\" and must start with \"{manifest.Name}.\" (spec/events.md)");
            }
        }

        foreach (var evt in manifest.Events)
        {
            if (evt.Entity is not null && !entities.ContainsKey(evt.Entity))
            {
                problems.Add($"event \"{evt.Name}\" names undeclared entity \"{evt.Entity}\"");
            }
        }

        foreach (var route in manifest.Ui?.Routes ?? [])
        {
            if (route.Permission is not null && !permissions.ContainsKey(route.Permission))
            {
                problems.Add($"ui route \"{route.Path}\" names undeclared permission \"{route.Permission}\"");
            }
        }

        foreach (var item in manifest.Ui?.Menu ?? [])
        {
            if (item.Permission is not null && !permissions.ContainsKey(item.Permission))
            {
                problems.Add($"ui menu item \"{item.Key}\" names undeclared permission \"{item.Permission}\"");
            }
        }

        return problems;
    }

    internal static string PascalModule(string name) => ManifestNaming.PascalModule(name);

    // spec/jobs.md section 2: the run permission is the module's own and has the scope of the job's tenancy; the schedule and the durations can be read.
    // spec/lines.md section 1: a lines entity is part of its parent: same module, same tenancy, one level, one per parent, and only its list.
    private static void CheckLines(List<string> problems, ModuleManifest manifest)
    {
        var prefix = PascalModule(manifest.Name) + ".";
        var entities = manifest.Entities.GroupBy(static e => e.Name, StringComparer.Ordinal).ToDictionary(static g => g.Key, static g => g.First(), StringComparer.Ordinal);
        var linesOfParent = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entity in manifest.Entities.Where(static e => e.LinesOf is not null))
        {
            var name = entity.LinesOf!.StartsWith(prefix, StringComparison.Ordinal) ? entity.LinesOf[prefix.Length..] : null;
            if (name is null || !entities.TryGetValue(name, out var parent))
            {
                problems.Add($"entity \"{entity.Name}\" linesOf \"{entity.LinesOf}\" must name an entity of this module, as \"{prefix}<Entity>\"");
                continue;
            }

            if (parent == entity)
            {
                problems.Add($"entity \"{entity.Name}\" cannot be its own lines");
            }
            else if (parent.LinesOf is not null)
            {
                problems.Add($"entity \"{entity.Name}\" is the lines of \"{name}\", which is itself lines: lines have no lines");
            }

            if (!linesOfParent.TryAdd(name, entity.Name))
            {
                problems.Add($"entity \"{name}\" has two lines entities, \"{linesOfParent[name]}\" and \"{entity.Name}\"");
            }

            if (entity.Tenancy != parent.Tenancy)
            {
                problems.Add($"entity \"{entity.Name}\" must have the tenancy of its parent \"{name}\"");
            }

            if (entity.SoftDelete || entity.Import || entity.Bulk || entity.History || entity.RecordAccess is not null)
            {
                problems.Add($"entity \"{entity.Name}\" is lines and cannot declare softDelete, import, bulk, history or recordAccess: it takes them from its parent");
            }

            var own = manifest.Operations.Where(o => o.Entity == entity.Name).ToList();
            if (own.Count > 1)
            {
                problems.Add($"entity \"{entity.Name}\" is lines and has only its list, not {own.Count} operations");
            }

            var reads = manifest.Operations.Where(o => o.Entity == name && o.Method == "GET").Select(static o => o.Permission).ToHashSet(StringComparer.Ordinal);
            foreach (var operation in own)
            {
                if (operation.Method != "GET" || operation.Path.Contains('{', StringComparison.Ordinal))
                {
                    problems.Add($"operation \"{operation.OperationId}\": lines are written through their parent, \"{entity.Name}\" has only its list");
                }
                else if (!reads.Contains(operation.Permission))
                {
                    problems.Add($"operation \"{operation.OperationId}\" lists lines and needs a permission that reads \"{name}\"");
                }
            }

            if (manifest.Events.Any(e => e.Entity == entity.Name && e.Direction == EventDirection.Publishes))
            {
                problems.Add($"entity \"{entity.Name}\" is lines and publishes no events: the events are the parent's");
            }
        }
    }

    // spec/many-rows.md section 1: a delete or an update, the permissions of many, and the collection actions under them.
    private static void CheckBulk(List<string> problems, ModuleManifest manifest, string prefix)
    {
        foreach (var entity in manifest.Entities.Where(static e => e.Bulk))
        {
            var own = manifest.Operations.Where(o => o.Entity == entity.Name).ToList();
            bool Single(string method) => own.Any(o => o.Method == method && o.Path.EndsWith('}'));
            bool Declared(string suffix) => manifest.Permissions.Any(p => p.Name.StartsWith(prefix, StringComparison.Ordinal) && p.Name.EndsWith(suffix, StringComparison.Ordinal) && p.Scope == PermissionScope.Tenant);
            if (own.Count == 0)
            {
                // The operations are not written yet: only the permissions can be asked for.
                if (!Declared(".DeleteMany") && !Declared(".ChangeMany"))
                {
                    problems.Add($"entity \"{entity.Name}\" has bulk but the module declares no DeleteMany or ChangeMany permission");
                }

                continue;
            }

            var needed = new[] { Single("DELETE") ? ".DeleteMany" : null, Single("PATCH") ? ".ChangeMany" : null }.OfType<string>().ToList();
            if (needed.Count == 0)
            {
                problems.Add($"entity \"{entity.Name}\" has bulk but neither a delete nor an update");
            }

            foreach (var suffix in needed.Where(s => !Declared(s)))
            {
                problems.Add($"entity \"{entity.Name}\" has bulk but the module declares no tenant permission \"{prefix}<Plural>{suffix}\"");
            }

            foreach (var operation in own)
            {
                var (action, suffix) = new[] { ("delete-many", ".DeleteMany"), ("change-many", ".ChangeMany"), ("restore-many", ".DeleteMany") }
                    .FirstOrDefault(a => operation.Path.EndsWith("/actions/" + a.Item1, StringComparison.Ordinal));
                if (action is null)
                {
                    continue;
                }

                if (operation.Permission?.EndsWith(suffix, StringComparison.Ordinal) != true)
                {
                    problems.Add($"operation \"{operation.OperationId}\" needs the entity's {suffix[1..]} permission");
                }

                if (action == "restore-many" && !entity.SoftDelete)
                {
                    problems.Add($"operation \"{operation.OperationId}\": only an entity with soft delete restores");
                }
            }
        }

        foreach (var tool in manifest.AgentTools)
        {
            if (tool.Risk != AgentToolRisk.High && manifest.Operations.Any(o => o.OperationId == tool.Operation && o.Path.EndsWith("/actions/delete-many", StringComparison.Ordinal)))
            {
                problems.Add($"agent tool \"{tool.Operation}\" deletes data and must have risk \"high\"");
            }
        }
    }

    // spec/import.md section 1: the permission Module.Plural.Import of the entity, scope tenant. The manifest does not name the plural; the create operation of the entity does, when the operations are listed.
    private static void CheckImport(List<string> problems, ModuleManifest manifest, ManifestEntity entity, Dictionary<string, PermissionDeclaration> permissions, string prefix)
    {
        var create = manifest.Operations.FirstOrDefault(o => o.Entity == entity.Name && o.OperationId.EndsWith("Create", StringComparison.Ordinal) && o.Permission is { } p && p.EndsWith(".Create", StringComparison.Ordinal))?.Permission;
        var expected = create is null ? null : create[..^".Create".Length] + ".Import";
        var declared = expected is null
            ? permissions.Values.Any(p => p.Name.StartsWith(prefix, StringComparison.Ordinal) && p.Name.EndsWith(".Import", StringComparison.Ordinal) && p.Scope == PermissionScope.Tenant)
            : permissions.TryGetValue(expected, out var permission) && permission.Scope == PermissionScope.Tenant;
        if (!declared)
        {
            problems.Add($"entity \"{entity.Name}\" declares import but the module declares no tenant permission \"{expected ?? prefix + "<Plural>.Import"}\"");
        }
    }

    // spec/files.md section 8.1: the permission Module.Plural.PublishImages of the entity, scope tenant. As for an import, the plural is read from the entity's create operation, when the operations are listed.
    private static void CheckPublicImages(List<string> problems, ModuleManifest manifest, ManifestEntity entity, Dictionary<string, PermissionDeclaration> permissions, string prefix)
    {
        var create = manifest.Operations.FirstOrDefault(o => o.Entity == entity.Name && o.OperationId.EndsWith("Create", StringComparison.Ordinal) && o.Permission is { } p && p.EndsWith(".Create", StringComparison.Ordinal))?.Permission;
        var expected = create is null ? null : create[..^".Create".Length] + ".PublishImages";
        var declared = expected is null
            ? permissions.Values.Any(p => p.Name.StartsWith(prefix, StringComparison.Ordinal) && p.Name.EndsWith(".PublishImages", StringComparison.Ordinal) && p.Scope == PermissionScope.Tenant)
            : permissions.TryGetValue(expected, out var permission) && permission.Scope == PermissionScope.Tenant;
        if (!declared)
        {
            problems.Add($"entity \"{entity.Name}\" declares publicImages but the module declares no tenant permission \"{expected ?? prefix + "<Plural>.PublishImages"}\"");
        }
    }

    // spec/history.md section 1: audited tenant data, and the permission Module.Plural.ReadHistory, scope tenant. The plural is the one of the entity's read, when the operations are listed.
    private static void CheckHistory(List<string> problems, ModuleManifest manifest, ManifestEntity entity, Dictionary<string, PermissionDeclaration> permissions, string prefix)
    {
        if (!entity.Auditing || entity.Tenancy == Tenancy.None)
        {
            problems.Add($"entity \"{entity.Name}\" declares history, so it must be audited tenant data: its history is read from the audit log");
        }

        var read = manifest.Operations.FirstOrDefault(o => o.Entity == entity.Name && o.Method == "GET" && o.Path.EndsWith('}') && o.Permission is { } p && p.EndsWith(".Read", StringComparison.Ordinal))?.Permission;
        var expected = read is null ? null : read[..^".Read".Length] + ".ReadHistory";
        var declared = expected is null
            ? permissions.Values.Any(p => p.Name.StartsWith(prefix, StringComparison.Ordinal) && p.Name.EndsWith(".ReadHistory", StringComparison.Ordinal) && p.Scope == PermissionScope.Tenant)
            : permissions.TryGetValue(expected, out var permission) && permission.Scope == PermissionScope.Tenant;
        if (!declared)
        {
            problems.Add($"entity \"{entity.Name}\" declares history but the module declares no tenant permission \"{expected ?? prefix + "<Plural>.ReadHistory"}\"");
        }
    }

    private static void CheckJob(List<string> problems, ManifestJob job, Dictionary<string, PermissionDeclaration> permissions)
    {
        // A queued job has no times of its own, is always of a tenant, and needs a permission to run a failed entry again (spec/jobs.md, section 9).
        if (job.Queue)
        {
            if (job.Schedule is not null)
            {
                problems.Add($"job \"{job.Name}\" is queued and must not declare \"schedule\"");
            }

            if (job.DeclaresMissedRuns)
            {
                problems.Add($"job \"{job.Name}\" is queued and must not declare \"missedRuns\"");
            }

            if (job.Tenancy == JobTenancy.Host)
            {
                problems.Add($"job \"{job.Name}\" is queued, so its tenancy must be \"perTenant\" or \"boundTenant\"");
            }

            if (job.RunPermission is null)
            {
                problems.Add($"job \"{job.Name}\" is queued and must declare a \"runPermission\"");
            }
        }

        if (job.RunPermission is not null)
        {
            if (!permissions.TryGetValue(job.RunPermission, out var permission))
            {
                problems.Add($"job \"{job.Name}\" names undeclared run permission \"{job.RunPermission}\"");
            }
            else if ((permission.Scope == PermissionScope.Host) != (job.Tenancy == JobTenancy.Host))
            {
                problems.Add($"job \"{job.Name}\" has tenancy \"{Jobs.JobDefinition.TenancyName(job.Tenancy)}\" but its run permission \"{job.RunPermission}\" has scope \"{(permission.Scope == PermissionScope.Host ? "host" : "tenant")}\"; it must be {(job.Tenancy == JobTenancy.Host ? "host" : "tenant")}");
            }
        }

        if (!Jobs.IsoDuration.TryParse(job.Timeout, out var timeout) || timeout <= TimeSpan.Zero)
        {
            problems.Add($"job \"{job.Name}\" has timeout \"{job.Timeout}\", which is not a positive ISO 8601 duration");
        }

        if (!Jobs.IsoDuration.TryParse(job.Retry.Backoff, out _))
        {
            problems.Add($"job \"{job.Name}\" has retry backoff \"{job.Retry.Backoff}\", which is not an ISO 8601 duration");
        }

        if (job.Schedule is { } schedule)
        {
            if (!Jobs.JobSchedule.TryParse(schedule.Cron, schedule.TimeZone, out _, out var problem))
            {
                problems.Add($"job \"{job.Name}\": {problem}");
            }

            if (schedule.Calendar is { } calendar && Jobs.WorkingDayCalendars.IsReserved(calendar) && !Jobs.WorkingDayCalendars.IsBuiltIn(calendar))
            {
                problems.Add($"job \"{job.Name}\" names calendar \"{calendar}\": names starting with \"workingDays\" are reserved for the built-in calendars, written exactly so, with the country code in upper case ({string.Join(", ", Jobs.WorkingDayCalendars.BuiltInNames)})");
            }
        }
    }

    private static string CamelModule(string name)
    {
        var parts = name.Split(['.', '-'], StringSplitOptions.RemoveEmptyEntries);
        var builder = new StringBuilder();
        for (var index = 0; index < parts.Length; index++)
        {
            builder.Append(index == 0 ? parts[index] : Capitalise(parts[index]));
        }

        return builder.ToString();
    }

    private static string Capitalise(string part) => char.ToUpperInvariant(part[0]) + part[1..];

    private static void CheckDefault(List<string> problems, string kind, string name, ManifestValueType type, JsonElement? value)
    {
        if (value is not { } element)
        {
            return;
        }

        var matches = type switch
        {
            ManifestValueType.Boolean => element.ValueKind is JsonValueKind.True or JsonValueKind.False,
            ManifestValueType.WholeNumber => element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out _),
            ManifestValueType.Number => element.ValueKind == JsonValueKind.Number,
            _ => element.ValueKind == JsonValueKind.String,
        };
        if (!matches)
        {
            problems.Add($"{kind} \"{name}\" has a default of kind {element.ValueKind} that does not match its valueType \"{(type == ManifestValueType.WholeNumber ? "integer" : type == ManifestValueType.Text ? "string" : type.ToString().ToLowerInvariant())}\"");
        }
    }

    private static string Name(Tenancy tenancy) => tenancy switch
    {
        Tenancy.None => "none",
        Tenancy.BoundTenant => "boundTenant",
        _ => "tenantScoped",
    };

    private static void CheckPrefix(List<string> problems, string kind, IEnumerable<string> names, string prefix)
    {
        foreach (var name in names)
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal))
            {
                problems.Add($"{kind} \"{name}\" must start with \"{prefix}\"");
            }
        }
    }

    private static void CheckDuplicates(List<string> problems, string kind, IEnumerable<string> values)
    {
        var seen = new HashSet<string>();
        foreach (var value in values)
        {
            if (!seen.Add(value))
            {
                problems.Add($"duplicate {kind} \"{value}\"");
            }
        }
    }
}

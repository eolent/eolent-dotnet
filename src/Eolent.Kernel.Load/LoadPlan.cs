using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Eolent.Kernel.Data;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Eolent.Kernel.Load;

// A mapping checked against the application: what each entry reads and writes, in the order in which the entries are loaded.
internal sealed class LoadPlan
{
    private static readonly string[] SecretEndings = ["password", "secret", "token", "apikey", "privatekey"];

    public required IReadOnlyList<PlanEntry> Entries { get; init; }

    public required TimeZoneInfo TimeZone { get; init; }

    public IReadOnlyList<PlanSeries> Series { get; init; } = [];

    public IReadOnlyList<PlanHistory> History { get; init; } = [];

    public IReadOnlyList<PlanFiles> Files { get; init; } = [];

    public static bool IsSecretName(string name)
    {
        var plain = name.Replace("_", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
        return SecretEndings.Any(e => plain.EndsWith(e, StringComparison.OrdinalIgnoreCase));
    }

    public static LoadPlan Build(
        LoadMapping mapping, IReadOnlyList<LoadWriter> writers, IReadOnlyList<LoadTransform> transforms, IModuleCatalog catalog, IReadOnlyModel? model = null, IReadOnlyList<LoadSeriesKey>? seriesKeys = null)
    {
        var problems = new List<string>();
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(mapping.TimeZone, out var zone))
        {
            problems.Add($"the time zone \"{mapping.TimeZone}\" is not known");
        }

        var entries = new List<PlanEntry>();
        foreach (var entry in mapping.Entities)
        {
            var where = $"{entry.Target} from {entry.Name}";
            var found = writers.Where(w => ManifestNaming.PascalModule(w.Module) + "." + w.Entity == entry.Target).ToList();
            if (found is not [var writer])
            {
                problems.Add($"{where}: the load program has {(found.Count == 0 ? "no" : "more than one")} writer for the entity");
                continue;
            }

            var declared = catalog.Find(writer.Module)?.Entities.FirstOrDefault(e => e.Name == writer.Entity);
            if (declared is null)
            {
                problems.Add($"{where}: no installed module declares the entity");
                continue;
            }

            if (declared.Tenancy != Tenancy.TenantScoped)
            {
                problems.Add($"{where}: the entity is not tenant-scoped, and a load writes into one tenant only");
            }

            if ((mapping.Source + ":" + entry.Name + ":").Length > LegacyIds.MaxPrefixLength)
            {
                problems.Add($"{where}: \"{mapping.Source}:{entry.Name}:\" is longer than {LegacyIds.MaxPrefixLength} characters; give the entry a shorter alias");
            }

            if (entry.Later.Count > 0 && !writer.CanUpdate)
            {
                problems.Add($"{where}: \"later\" fills fields after the record is written, so the writer needs an update");
            }

            entries.Add(new PlanEntry(entry, writer, ManifestNaming.PascalModule(writer.Module) + "." + writer.Entity));
        }

        foreach (var repeated in entries.GroupBy(static e => (e.Entity, e.Mapping.Name)).Where(static g => g.Count() > 1))
        {
            problems.Add($"{repeated.Key.Entity}: two entries have the name \"{repeated.Key.Name}\" in legacy identifiers");
        }

        foreach (var entry in entries)
        {
            entry.Resolve(mapping, entries, transforms, problems);
            if (model is not null)
            {
                entry.Check(model, problems);
            }
        }

        foreach (var check in mapping.Checks)
        {
            var where = $"check \"{check.Id}\"";
            var matched = entries.Where(e => e.Entity == check.Target.Entity && e.Mapping.From == check.Table).ToList();
            if (matched.Count == 0)
            {
                problems.Add($"{where}: no entry writes {check.Target.Entity} from {check.Table}");
                continue;
            }

            foreach (var property in new[] { check.Target.Field, check.Target.By }.OfType<string>())
            {
                if (matched[0].Writer.RecordType.GetProperty(PlanSeries.PropertyName(property)) is null)
                {
                    problems.Add($"{where}: {matched[0].Writer.RecordType.Name} has no property for \"{property}\"");
                }
            }

            if ((check.By is null) != (check.Target.By is null))
            {
                problems.Add($"{where}: the groups are named on both sides, with \"by\" and \"target.by\", or on neither");
            }

            if (mapping.Checks.Count(c => c.Id == check.Id) > 1)
            {
                problems.Add($"{where}: two checks have this name");
            }
        }

        foreach (var merge in mapping.Merge)
        {
            var where = $"merge of {merge.Entity}";
            var matched = entries.Where(e => e.Entity == merge.Entity).ToList();
            if (matched.Count == 0)
            {
                problems.Add($"{where}: no entry writes it");
            }
            else
            {
                foreach (var by in merge.By.Where(b => !matched.Any(e => e.Fields.Any(f => f.Name == b.Field))))
                {
                    problems.Add($"{where}: no entry maps \"{by.Field}\"");
                }
            }

            if (mapping.Merge.Count(m => m.Entity == merge.Entity) > 1)
            {
                problems.Add($"{where}: it has two rules");
            }
        }

        var series = PlanSeries.Read(mapping, entries, seriesKeys ?? [], problems);
        var files = PlanFiles.Build(mapping, mapping.Files, entries, problems);
        var history = PlanHistory.Build(mapping, mapping.History, entries, [.. entries.Select(e => catalog.Find(e.Writer.Module)).Distinct()], problems);

        var ordered = new List<PlanEntry>();
        if (problems.Count == 0)
        {
            // The target of every reference first; otherwise the order of the mapping.
            var left = entries.ToList();
            while (left.Count > 0)
            {
                var next = left.FirstOrDefault(e => e.DependsOn.All(ordered.Contains));
                if (next is null)
                {
                    problems.Add("the references of " + string.Join(", ", left.Select(static e => e.Entity).Distinct(StringComparer.Ordinal)) + " form a cycle");
                    break;
                }

                ordered.Add(next);
                left.Remove(next);
            }
        }

        return problems.Count > 0 ? throw new LoadRefusedException(problems) : new LoadPlan { Entries = ordered, TimeZone = zone!, Series = series, History = history, Files = files };
    }
}

internal sealed class PlanEntry(MappingEntry mapping, LoadWriter writer, string entity)
{
    public MappingEntry Mapping { get; } = mapping;

    public LoadWriter Writer { get; } = writer;

    public string Entity { get; } = entity;

    public LoadRead Read { get; private set; } = null!;

    // The position of each column name, as the mapping writes it, in a row.
    public Dictionary<string, int> Columns { get; } = new(StringComparer.Ordinal);

    public List<PlanField> Fields { get; } = [];

    // Fields of the request that no rule names and that must still be sent, empty.
    public List<string> Empty { get; } = [];

    public HashSet<PlanEntry> DependsOn { get; } = [];

    // What the application's data model says about the entry: the class of the records, and the places of a field that is rounded.
    public void Check(IReadOnlyModel model, List<string> problems)
    {
        var where = $"{Entity} from {Mapping.Name}";
        var type = model.FindEntityType(Writer.RecordType);
        if (type?.FindPrimaryKey() is not { Properties: [var key] } || key.ClrType != typeof(Guid))
        {
            problems.Add($"{where}: the data model has no entity {Writer.RecordType.Name} with a Guid key");
            return;
        }

        for (var i = 0; i < Fields.Count; i++)
        {
            if (Fields[i].Rule.Round != true)
            {
                continue;
            }

            if (type.FindProperty(PlanSeries.PropertyName(Fields[i].Name)) is { } column && EolentDbContext.ScaleOf(column) is { } scale)
            {
                Fields[i] = Fields[i] with { Scale = scale };
            }
            else
            {
                problems.Add($"{where}: field \"{Fields[i].Name}\": \"round\" needs a column of {Writer.RecordType.Name} with that name and a fixed number of decimal places");
            }
        }
    }

    public void Resolve(LoadMapping source, IReadOnlyList<PlanEntry> entries, IReadOnlyList<LoadTransform> transforms, List<string> problems)
    {
        var where = $"{Entity} from {Mapping.Name}";
        var columns = new List<LoadColumn>();
        bool Secret(string table, string column) => LoadPlan.IsSecretName(column) || source.SecretColumns.Contains(table + "." + column, StringComparer.Ordinal);

        void Column(string name)
        {
            if (Columns.ContainsKey(name))
            {
                return;
            }

            var dot = name.LastIndexOf('.');
            var (table, column) = dot < 0 ? (Mapping.From, name) : (name[..dot], name[(dot + 1)..]);
            int? join = null;
            if (table != Mapping.From)
            {
                join = Enumerable.Range(0, Mapping.Join.Count).Cast<int?>().FirstOrDefault(i => Mapping.Join[i!.Value].Table == table);
                if (join is null)
                {
                    problems.Add($"{where}: the column \"{name}\" is of a table that the entry does not read");
                    return;
                }
            }

            if (Secret(table, column))
            {
                problems.Add($"{where}: the column \"{name}\" is secret and is never read");
            }

            // The same column written with and without its table is read once.
            var at = columns.IndexOf(new LoadColumn(join, column));
            if (at < 0)
            {
                at = columns.Count;
                columns.Add(new LoadColumn(join, column));
            }

            Columns[name] = at;
        }

        foreach (var key in Mapping.Key)
        {
            Column(key);
        }

        var keyLength = columns.Count;
        foreach (var join in Mapping.Join)
        {
            // Used in the query without being selected.
            if (Secret(join.Table, join.Column) || Secret(Mapping.From, join.Of))
            {
                problems.Add($"{where}: the join of \"{join.Table}\" uses a secret column");
            }
        }

        foreach (var condition in Mapping.Where)
        {
            Column(condition.Column);
        }

        var properties = Writer.Request.Properties.ToDictionary(static p => p.Name, StringComparer.Ordinal);
        foreach (var (name, rule) in Mapping.Fields.OrderBy(static f => f.Key, StringComparer.Ordinal))
        {
            var field = $"{where}: field \"{name}\"";
            if (!properties.TryGetValue(name, out var property))
            {
                problems.Add($"{field} is not a field of the create request");
                continue;
            }

            if (LoadPlan.IsSecretName(name))
            {
                problems.Add($"{field} holds a secret and is not loaded");
            }

            if (!LoadValues.IsSupported(property.PropertyType))
            {
                problems.Add($"{field} has a type that a column cannot fill");
            }

            var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            if (rule.User is not null)
            {
                if (source.Users is null)
                {
                    problems.Add($"{field}: \"user\" needs the \"users\" part of the mapping");
                }

                if (type != typeof(Guid))
                {
                    problems.Add($"{field}: \"user\" fills a field that holds an id");
                }
            }

            if (rule.Default is not null && (rule.Ref is not null || rule.User is not null))
            {
                problems.Add($"{field}: a reference or a user has no \"default\"");
            }

            if (rule.Round == true && type != typeof(decimal) && type != typeof(double) && type != typeof(float))
            {
                problems.Add($"{field}: \"round\" is for a decimal field");
            }

            LoadTransform? transform = null;
            if (rule.Transform is { } function && (transform = transforms.FirstOrDefault(t => t.Name == function)) is null)
            {
                problems.Add($"{field}: the load program has no transform \"{function}\"");
            }

            PlanEntry? target = null;
            IReadOnlyList<string> of = rule.Sum ?? rule.Join ?? rule.First ?? (rule.Ref is not null ? rule.Columns : null) ?? (rule.Column is { } one ? [one] : rule.User is { } user ? [user] : []);
            foreach (var column in of)
            {
                Column(column);
            }

            if (rule.Ref is { } referenced)
            {
                var targets = entries.Where(e => e.Entity == referenced && (rule.Table is null || rule.Table == e.Mapping.Alias || rule.Table == e.Mapping.From)).ToList();
                if (targets is not [var found])
                {
                    problems.Add(targets.Count == 0
                        ? $"{field}: the mapping has no entry of {referenced}{(rule.Table is null ? string.Empty : " from " + rule.Table)}"
                        : $"{field}: {referenced} has several entries, so \"table\" must name one");
                }
                else
                {
                    target = found;
                    if (!Mapping.Later.Contains(name, StringComparer.Ordinal))
                    {
                        DependsOn.Add(found);
                    }

                    if (found.Mapping.Key.Count != of.Count)
                    {
                        problems.Add($"{field}: the key of {referenced} from {found.Mapping.Name} has {found.Mapping.Key.Count} columns, the reference {of.Count}");
                    }
                }
            }

            Fields.Add(new PlanField(name, property, rule, of, transform, target));
        }

        foreach (var property in properties.Values.Where(p => p.IsRequired && !Mapping.Fields.ContainsKey(p.Name)))
        {
            if (property.IsSetNullable || (property.AssociatedParameter?.IsNullable ?? false))
            {
                Empty.Add(property.Name);
            }
            else
            {
                problems.Add($"{where}: the create request needs the field \"{property.Name}\", which no rule fills");
            }
        }

        foreach (var name in Mapping.Later)
        {
            var field = Fields.FirstOrDefault(f => f.Name == name);
            if (field is null || !(field.Property.IsSetNullable || (field.Property.AssociatedParameter?.IsNullable ?? false)))
            {
                problems.Add($"{where}: \"later\" names \"{name}\", which must be a field that a rule fills and that the record can be stored without");
            }
        }

        Read = new LoadRead
        {
            From = Mapping.From,
            Query = Mapping.Query,
            Joins = [.. Mapping.Join.Select(static j => new LoadJoin(j.Table, j.Column, j.Of))],
            Columns = columns,
            KeyLength = keyLength,
            IsSecret = column => Secret(Mapping.From, column),
        };
    }
}

internal sealed record PlanField(string Name, JsonPropertyInfo Property, MappingRule Rule, IReadOnlyList<string> Columns, LoadTransform? Transform, PlanEntry? Target)
{
    // The decimal places the value is rounded to; null when it is not.
    public int? Scale { get; init; }
}

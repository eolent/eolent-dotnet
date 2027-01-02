using System.Globalization;
using System.Linq;
using System.Text;

namespace Eolent.Cli;

// The loading operation of a generated entity (spec/load.md section 5): its legacyId, the request of a load, the business rules and the two methods of the service. A mirror has none: a sync writes it. A numbered entity has none (hub ADR 0056):
// its series would number a loaded record anew, and a load keeps old numbers.
internal static partial class EntityGenerator
{
    private static bool Loads(EntityDefinition entity) => !entity.Mirror && entity.NumberField is null;

    private const string LegacyIdProperty = "\n    /// <summary>The identifier of the record in the system it was loaded from (ADR 0009, rule 5), or null for a record made here. It is internal to the module: no response holds it.</summary>\n    [AuditIgnore]\n    public string? LegacyId { get; set; }\n";

    private const string LegacyIdModel = "            entity.Property(static e => e.LegacyId).HasMaxLength(100).HasExactText();\n            entity.HasIndex(static e => new { e.TenantId, e.LegacyId }).IsUnique();\n";

    // The request of a load and the business rules, in a file of their own.
    private static string LoadFile(EntityDefinition entity)
    {
        var parameters = entity.ClientFields.Select(static f => $"{f.CreateType} {f.Name}")
            .Concat(entity.Fields.Where(static f => f.Server).Select(static f => $"{f.ChangeType} {f.Name} = null"))
            .Concat(["DateTimeOffset? CreatedAt = null", "DateTimeOffset? UpdatedAt = null"]);
        var docs = string.Concat(entity.ClientFields.Concat(entity.Fields.Where(static f => f.Server)).Select(static f => $"/// <param name=\"{f.Name}\">The {f.Wire}.</param>\n"));
        var body = entity.Secrets.Count == 0 ? ";" : "\n{\n    /// <summary>Only the name of the type: a record would print its values, and one of them is a secret.</summary>\n    public override string ToString() => nameof(Load@Entity@);\n}";
        return $$"""
            using System;
            using System.Collections.Generic;
            {{(entity.Fields.Any(static f => f.IsJson) ? "using Eolent.Kernel.Domain;\n" : string.Empty)}}using Eolent.Kernel.Errors;
            using @Ns@.Domain;

            namespace @Ns@.Application;

            /// <summary>What a load writes of one @Entity@ (spec/load.md section 5): what a client sends, what only the module writes, and the old times. The mapping of the load names these properties.</summary>
            {{docs}}/// <param name="CreatedAt">When the old system created the record, or null for now.</param>
            /// <param name="UpdatedAt">When the old system last changed it, or null for the time of creation.</param>
            public sealed record Load@Entity@({{string.Join(", ", parameters)}}){{body}}

            /// <summary>The business rules of a @Entity@: what it must obey besides its types, lengths, unique values and references. A create and a change refuse a record that breaks one.</summary>
            public static class @Entity@BusinessRules
            {
                /// <summary>
                /// The codes of the rules that a load may pass: it writes the record as the old system had it and marks it with the code (spec/load.md section 5.2). A rule whose code is not here rejects the row of a
                /// load, as it refuses a create.
                /// </summary>
                public static readonly IReadOnlyList<string> LoadMayMark = [];

                /// <summary>The rules that <paramref name="entity"/> breaks, each as <c>new ValidationItem("@Module@.@Entity@.NameOfTheRule", "/field")</c>.</summary>
                public static IEnumerable<ValidationItem> Check(@Entity@ entity)
                {
                    ArgumentNullException.ThrowIfNull(entity);
                    return [];
                }
            }

            """;
    }

    // The value a request gives a client field; id is what a secret is bound to.
    private static string Given(EntityField f, string id)
        => f.Default is not null
            ? $"request.{f.Name} ?? Create@Entity@Validator.{f.Name}Default"
            : f.IsSecret
                ? f.Required
                    ? $"_secrets.Protect(@Entity@Secrets.{f.Name}, {id}, request.{f.Name})"
                    : $"request.{f.Name} is {{ }} new{f.Name} ? _secrets.Protect(@Entity@Secrets.{f.Name}, {id}, new{f.Name}) : null"
                : $"request.{f.Name}{(f.Required && f.IsValue ? "!.Value" : string.Empty)}";

    // What a load gives the fields that only the module writes; one that it leaves out stays as a create would have it.
    internal static string ServerGiven(EntityDefinition entity, string source, string indent)
        => string.Concat(entity.Fields.Where(static f => f.Server).Select(f => $"{indent}if ({source}.{f.Name} is {{ }} given{f.Name})\n{indent}{{\n{indent}    entity.{f.Name} = given{f.Name};\n{indent}}}\n\n"));

    // The validator covers only what a client sends.
    internal static string ServerChecks(EntityDefinition entity)
    {
        var checks = new StringBuilder();
        foreach (var f in entity.Fields.Where(static f => f.Server))
        {
            var wrong = f.Values is not null ? $"!Create@Entity@Validator.{f.Name}Values.Contains(value{f.Name})"
                : f.Type == FieldType.String ? $"value{f.Name}.Length > Create@Entity@Validator.{f.Name}Length"
                : f.Type == FieldType.Decimal ? $"Math.Abs(value{f.Name}) >= Create@Entity@Validator.{f.Name}Max"
                : null;
            if (wrong is not null)
            {
                checks.Append(CultureInfo.InvariantCulture, $"        if (request.{f.Name} is {{ }} value{f.Name} && {wrong})\n        {{\n            throw new EolentValidationException([ValidationItem.Invalid(\"/{f.Wire}\")]);\n        }}\n\n");
            }
        }

        return checks.ToString();
    }

    private static string LoadedView(EntityDefinition entity)
        => $"new Create@Entity@({string.Join(", ", entity.ClientFields.Select(static f => "request." + f.Name))})";

    // The create, the loading operation and the private path they share.
    private static string LoadMethods(EntityDefinition entity, string assign, string commit)
    {
        var department = entity.Owned == "department";
        var secrets = entity.Secrets.Count > 0;
        var choose = department
            ? "        var departmentId = loaded is null\n            ? await RecordOwnership.ChooseDepartmentAsync(_departments, \"@modulekey@.@Entity@\", request.DepartmentId, cancellationToken).ConfigureAwait(false)\n            : await LoadedDepartmentAsync(request.DepartmentId, cancellationToken).ConfigureAwait(false);\n"
            : string.Empty;
        var reload = new StringBuilder();
        foreach (var f in entity.ClientFields.Where(f => !(department && f.Name == "DepartmentId")))
        {
            reload.Append(CultureInfo.InvariantCulture, $"        entity.{f.Name} = {Given(f, "entity.Id")};\n");
        }

        if (department)
        {
            // An old record that lost its department loses it here too, and the load marks it. An unchanged one is not asked about again: it may have been closed since.
            reload.Append("        if (request.DepartmentId != entity.DepartmentId)\n        {\n            entity.DepartmentId = await LoadedDepartmentAsync(request.DepartmentId, cancellationToken).ConfigureAwait(false);\n        }\n\n");
        }

        var departmentMethod = department
            ? """


                // A load has no caller: the department of the old record is taken as it is, when there is such a department. A record without one is marked by the load.
                private async Task<Guid?> LoadedDepartmentAsync(Guid? requested, CancellationToken cancellationToken)
                {
                    if (requested is { } id && !await _departments.IsActiveAsync(id, cancellationToken).ConfigureAwait(false))
                    {
                        throw new EolentValidationException([new ValidationItem("Eolent.Validation.UnknownValue", "/departmentId")]);
                    }

                    return requested;
                }
            """
            : string.Empty;
        var refs = ReferenceChecks(entity, "request");

        return $$"""
                /// <summary>Creates a @Entity@.</summary>
                public Task<@Entity@> CreateAsync(Create@Entity@ request, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(request);
                    return AddAsync(request, null, cancellationToken);
                }

                /// <summary>
                /// The loading operation of a @Entity@ (spec/load.md section 5): the create of a record of an old system, by the same path as <see cref="CreateAsync(Create@Entity@, CancellationToken)"/>. A broken rule of <see cref="@Entity@BusinessRules"/>
                /// is given to <paramref name="mark"/> and the record is written as it is. Only a load calls it.
                /// </summary>
                public Task<@Entity@> LoadAsync(Load@Entity@ request, string legacyId, Action<string, string?> mark, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(request);
                    ArgumentException.ThrowIfNullOrEmpty(legacyId);
                    ArgumentNullException.ThrowIfNull(mark);
                    RefuseOutsideLoad();
            {{ServerChecks(entity)}}        return AddAsync({{LoadedView(entity)}}, (request, legacyId, mark), cancellationToken);
                }

                /// <summary>The loading operation for a record that a load made before and whose old row changed (spec/load.md section 9.2). Only a load calls it.</summary>
                public async Task ReloadAsync(Guid id, Load@Entity@ request, Action<string, string?> mark, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(request);
                    ArgumentNullException.ThrowIfNull(mark);
                    RefuseOutsideLoad();
                    new Create@Entity@Validator().Validate({{LoadedView(entity)}}).ThrowIfInvalid();
            {{refs}}
            {{ServerChecks(entity)}}        var entity = await GetRequiredAsync(id, cancellationToken).ConfigureAwait(false);
            @LookupBegin@
                    await RefuseTakenCodeAsync(request.Code, id, cancellationToken).ConfigureAwait(false);
            @LookupEnd@
            {{reload}}{{ServerGiven(entity, "request", "        ")}}        entity.UpdatedAt = request.UpdatedAt ?? _time.GetUtcNow();
                    Judge(entity, mark);
                    await {{commit}}(cancellationToken).ConfigureAwait(false);
                }

                // Everything a create does. A rule that is added here holds for a load too; a rule of @Entity@BusinessRules refuses a create and marks a load.
                private async Task<@Entity@> AddAsync(Create@Entity@ request, (Load@Entity@ Old, string LegacyId, Action<string, string?> Mark)? loaded, CancellationToken cancellationToken)
                {
                    new Create@Entity@Validator().Validate(request).ThrowIfInvalid();
            {{refs}}
            @LookupBegin@
                    await RefuseTakenCodeAsync(request.Code, null, cancellationToken).ConfigureAwait(false);
            @LookupEnd@
            {{choose}}
                    var now = _time.GetUtcNow();
            {{(secrets ? "        var id = _ids.NewId();\n" : string.Empty)}}        var entity = new @Entity@ { Id = {{(secrets ? "id" : "_ids.NewId()")}}, {{assign}}, CreatedAt = now, UpdatedAt = now };
                    if (loaded is { } load)
                    {
                        entity.LegacyId = load.LegacyId;
            {{ServerGiven(entity, "load.Old", "            ")}}            entity.CreatedAt = load.Old.CreatedAt ?? now;
                        entity.UpdatedAt = load.Old.UpdatedAt ?? entity.CreatedAt;
                    }

                    Judge(entity, loaded?.Mark);
            {{(entity.NumberField is null ? string.Empty : "        await _sequences.EnsureAsync(@Entity@.NumberSeries, 1, cancellationToken).ConfigureAwait(false);\n")}}        _store.Add(entity);
                    await {{commit}}(cancellationToken).ConfigureAwait(false);
                    return entity;
                }

                private static void RefuseOutsideLoad()
                {
                    if (!LoadScope.IsActive)
                    {
                        throw new InvalidOperationException("Only a load calls a loading operation (spec/load.md section 5).");
                    }
                }

                private static void Judge(@Entity@ entity, Action<string, string?>? mark)
                {
                    var broken = @Entity@BusinessRules.Check(entity).ToList();
                    if (mark is null)
                    {
                        if (broken.Count > 0)
                        {
                            throw new EolentValidationException(broken);
                        }

                        return;
                    }

                    foreach (var item in broken)
                    {
                        mark(item.Code, item.BodyPath?.TrimStart('/'));
                    }
                }{{departmentMethod}}
            """;
    }

    private static string LoadTest(EntityDefinition entity, string sample)
        => !Loads(entity) ? string.Empty : $$"""

                [Fact]
                public async Task The_loading_operation_is_refused_outside_a_load()
                {
                    var (service, store, _) = Create();
                    await Assert.ThrowsAsync<InvalidOperationException>(() => service.LoadAsync(new Load@Entity@({{sample}}), "old:1", static (_, _) => { }, CancellationToken.None));
                    Assert.Empty(store.Rows);
                }

            """;
}

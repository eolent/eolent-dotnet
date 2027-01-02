using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Eolent.Cli;

// The loading operation of the lines of a record (spec/load.md section 5.5): the request of a load, the business rules and the service a load writes a line with. The lines have no operation of their own in the API.
internal static partial class LinesGenerator
{
    private static string LoadFile(LinesShape s)
    {
        var (parent, child) = (s.Parent, s.Child);
        var lookups = s.Targets;
        var server = s.Line.Fields.Where(static f => f.Server).ToList();
        var parameters = Join(s.Client.Select(static f => $"{f.CreateType} {f.Name}").Concat(server.Select(static f => $"{f.ChangeType} {f.Name} = null")).Prepend($"Guid {s.ParentId}").Append("int? Position = null"), ", ");
        var docs = Join(s.Client.Concat(server).Select(static f => $"/// <param name=\"{f.Name}\">The {f.Wire}.</param>")
            .Prepend($"/// <param name=\"{s.ParentId}\">The {parent} of the line.</param>")
            .Append("/// <param name=\"Position\">The place of the line among those of its record, or null to keep it, which for a new line is after the last.</param>"));
        var input = Join(s.Client.Select(static f => "request." + f.Name).Prepend("null"), ", ");
        var values = Join(s.Client.Select(static f => "        line." + f.Name + " = " + (f.Default is not null ? $"input.{f.Name} ?? {{child}}Validator.{f.Name}Default"
            : f.Required ? $"input.{f.Name}{(f.IsValue ? "!.Value" : "!")}"
            : f.IsText ? $"string.IsNullOrEmpty(input.{f.Name}) ? null : input.{f.Name}"
            : $"input.{f.Name}") + ";")).Replace("{child}", child, StringComparison.Ordinal);
        var defaults = Join(server.Where(static f => f.Default is not null).Select(f => $"        line.{f.Name} = {child}Validator.{f.Name}Default;"));
        var given = EntityGenerator.ServerGiven(s.Line, "request", "        ").Replace("entity.", "line.", StringComparison.Ordinal);
        var serverChecks = EntityGenerator.ServerChecks(s.Line).Replace("Create@Entity@Validator", child + "Validator", StringComparison.Ordinal);
        var fields = string.Concat(lookups.Select(static t => $"    private readonly I{t}Lookup _{Camel(t)}Lookup;\n"));
        var ctor = string.Concat(lookups.Select(static t => $", I{t}Lookup {Camel(t)}Lookup"));
        var assigns = string.Concat(lookups.Select(static t => $"\n        ArgumentNullException.ThrowIfNull({Camel(t)}Lookup);\n        _{Camel(t)}Lookup = {Camel(t)}Lookup;"));
        var references = Join(s.Line.Fields.Where(static f => f.Reference is not null).Select(static f =>
            $"        if (input.{f.Name} is {{ }} {f.Wire} && await _{Camel(f.Reference!)}Lookup.GetAsync({f.Wire}, cancellationToken).ConfigureAwait(false) is null)\n        {{\n            errors.Add(ValidationItem.Invalid(\"/{f.Wire}\"));\n        }}\n"));
        var valuesOf = s.Total is null
            ? $"new {child}Values()"
            : $"new {child}Values(l.{s.Total.First.Name}, l.{s.Total.Second.Name})";
        var compute = s.Total is null ? string.Empty : $$"""

                    // The one function that a save uses, over the lines in their order. An old total is never written.
                    var ordered = lines.OrderBy(static l => l.Position).ThenBy(static l => l.Id).ToList();
                    var computed = {{s.Totals}}.Of([.. ordered.Select(static l => {{valuesOf}})]);
                    if (computed.Amounts[ordered.IndexOf(line)] is not { } amount || computed.{{s.Total.Name}} is not { } total)
                    {
                        throw new EolentValidationException([new ValidationItem("Eolent.Validation.OutOfRange", "/{{s.Total.Wire}}")]);
                    }

                    line.Amount = amount;
                    record.{{s.Total.Name}} = total;
            """;
        var saved = s.Total is null ? string.Empty : "record, lines, ";
        var savedParameters = s.Total is null ? string.Empty : $"{parent} record, List<{child}> lines, ";
        var asyncCheck = references.Length > 0;
        var check = asyncCheck
            ? $"    private async Task CheckAsync({child}Input input, CancellationToken cancellationToken)\n    {{\n        var errors = new List<ValidationItem>();\n        new {child}Validator().Validate(input).AddTo(errors);\n{references}\n        if (errors.Count > 0)\n        {{\n            throw new EolentValidationException(errors);\n        }}\n    }}"
            : $"    private static void Check({child}Input input)\n    {{\n        var errors = new List<ValidationItem>();\n        new {child}Validator().Validate(input).AddTo(errors);\n        if (errors.Count > 0)\n        {{\n            throw new EolentValidationException(errors);\n        }}\n    }}";
        var checking = asyncCheck ? "await CheckAsync(input, cancellationToken).ConfigureAwait(false);" : "Check(input);";
        var contracts = lookups.Count > 0 ? $"using {s.Ns}.Contracts;\n" : string.Empty;
        var domainKinds = s.Line.Fields.Any(static f => f.IsJson) ? "using Eolent.Kernel.Domain;\n" : string.Empty;
        return $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            {{domainKinds}}using Eolent.Kernel.Errors;
            using Eolent.Kernel.Identifiers;
            using Eolent.Kernel.Lines;
            using Eolent.Kernel.Loading;
            using Eolent.Kernel.Persistence;
            using Eolent.Kernel.Validation;
            {{contracts}}using {{s.Ns}}.Domain;

            namespace {{s.Ns}}.Application;

            /// <summary>What a load writes of one {{child}} (spec/load.md section 5.5). The mapping of the load names these properties.</summary>
            {{docs}}
            public sealed record Load{{child}}({{parameters}});

            /// <summary>The business rules of a {{child}} besides its types, lengths, unique values and references.</summary>
            public static class {{child}}BusinessRules
            {
                /// <summary>The codes of the rules that a load may pass, marking the line. A rule that a load enforces only here holds for no save: add it to the rules of a save too.</summary>
                public static readonly IReadOnlyList<string> LoadMayMark = [];

                /// <summary>The rules that <paramref name="line"/> breaks, each as <c>new ValidationItem("{{s.Module}}.{{child}}.NameOfTheRule", "/field")</c>.</summary>
                public static IEnumerable<ValidationItem> Check({{child}} line)
                {
                    ArgumentNullException.ThrowIfNull(line);
                    return [];
                }
            }

            /// <summary>
            /// The loading operation of a {{child}} (spec/load.md section 5.5): a load writes one line of a {{parent}} that it loaded before. What the server computes of the lines is computed as by a save, and the line is
            /// saved with its record, by one unit of work, so the {{parent}}'s version moves. Only a load calls it; no operation of the API reaches it.
            /// </summary>
            public sealed class {{child}}Service
            {
                private readonly {{parent}}Service _records;
                private readonly I{{child}}Store _lines;
                private readonly IUnitOfWork _unit;
                private readonly IIdGenerator _ids;
                private readonly LineLimit _limit;
            {{fields}}
                /// <summary>Creates the service.</summary>
                public {{child}}Service({{parent}}Service records, I{{child}}Store lines, IUnitOfWork unit, IIdGenerator ids, LineLimit limit{{ctor}})
                {
                    ArgumentNullException.ThrowIfNull(records);
                    ArgumentNullException.ThrowIfNull(lines);
                    ArgumentNullException.ThrowIfNull(unit);
                    ArgumentNullException.ThrowIfNull(ids);
                    ArgumentNullException.ThrowIfNull(limit);
                    _records = records;
                    _lines = lines;
                    _unit = unit;
                    _ids = ids;
                    _limit = limit;{{assigns}}
                }

                /// <summary>Adds the line of an old row to its {{parent}}.</summary>
                public async Task<{{child}}> LoadAsync(Load{{child}} request, string legacyId, Action<string, string?> mark, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(request);
                    ArgumentException.ThrowIfNullOrEmpty(legacyId);
                    ArgumentNullException.ThrowIfNull(mark);
                    RefuseOutsideLoad();
            {{serverChecks}}        var input = new {{child}}Input({{input}});
                    {{checking}}
                    var record = await _records.GetRequiredAsync(request.{{s.ParentId}}, cancellationToken).ConfigureAwait(false);
                    var lines = (await _lines.OfAsync(record.Id, cancellationToken).ConfigureAwait(false)).ToList();
                    _limit.Check(lines.Count + 1);
                    var line = new {{child}} { Id = _ids.NewId(), {{s.ParentId}} = record.Id, Position = request.Position ?? (lines.Count == 0 ? 0 : lines.Max(static l => l.Position) + 1) };
            {{values}}
            {{defaults}}
            {{given}}        _lines.Add(line);
                    lines.Add(line);
                    await SaveAsync({{saved}}line, mark, cancellationToken).ConfigureAwait(false);
                    return line;
                }

                /// <summary>Changes a line that a load made and whose old row changed (spec/load.md section 9.2). A line that the old data moved to another {{parent}} is refused.</summary>
                public async Task ReloadAsync(Guid id, Load{{child}} request, Action<string, string?> mark, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(request);
                    ArgumentNullException.ThrowIfNull(mark);
                    RefuseOutsideLoad();
            {{serverChecks}}        var input = new {{child}}Input({{input}});
                    {{checking}}
                    var record = await _records.GetRequiredAsync(request.{{s.ParentId}}, cancellationToken).ConfigureAwait(false);
                    var lines = (await _lines.OfAsync(record.Id, cancellationToken).ConfigureAwait(false)).ToList();
                    var line = lines.FirstOrDefault(l => l.Id == id) ?? throw new EolentValidationException([ValidationItem.Invalid("/{{s.ParentIdWire}}")]);
                    line.Position = request.Position ?? line.Position;
            {{values}}
            {{given}}        await SaveAsync({{saved}}line, mark, cancellationToken).ConfigureAwait(false);
                }

            {{check}}

                private async Task SaveAsync({{savedParameters}}{{child}} line, Action<string, string?> mark, CancellationToken cancellationToken)
                {
            {{compute}}
                    foreach (var item in {{child}}BusinessRules.Check(line))
                    {
                        mark(item.Code, item.BodyPath?.TrimStart('/'));
                    }

                    await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
                }

                private static void RefuseOutsideLoad()
                {
                    if (!LoadScope.IsActive)
                    {
                        throw new InvalidOperationException("Only a load calls a loading operation (spec/load.md section 5).");
                    }
                }
            }

            """;
    }
}

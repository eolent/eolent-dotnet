using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Eolent.Cli;

/// <summary>
/// The entity a <c>ref=Entity</c> field points at, as the screens of the referencing entity need it: where its list and its record are in the API and which field names a row. They are read from the
/// target's definition (docs/plans/web-delegation.md), which <c>entity add</c> writes for every entity, not guessed from the name, because the plural and the display field are the target's own choices.
/// </summary>
/// <param name="Entity">The target's name (<c>Ticket</c>).</param>
/// <param name="Plural">Its plural (<c>Tickets</c>): the address of its page and its Read permission.</param>
/// <param name="ApiPath">The path of its list under <c>/api/v1</c> (<c>tickets</c>).</param>
/// <param name="IdParam">The name of the id in the path of its record (<c>ticketId</c>).</param>
/// <param name="Display">The wire name of the field that names a row (<c>title</c>).</param>
/// <param name="Module">The target's module where it is not the module of the referring entity (an imported reference): its Read permission is that module's.</param>
/// <param name="Lookup">Whether the target is a lookup (a list a tenant manages): the form then offers a select of all its rows instead of a search.</param>
/// <param name="Label">What the screens call one record of the target, where its name does not read well.</param>
internal sealed record ReferenceTarget(string Entity, string Plural, string ApiPath, string IdParam, string Display, bool Lookup = false, string? Module = null, string? Label = null)
{
    /// <summary>The permission that reads the target, where it is not <c>Module.Plural.Read</c>.</summary>
    public string? ReadPermission { get; init; }

    /// <summary>False where one record of the target has no page of its own: its name is not a link.</summary>
    public bool Page { get; init; } = true;

    /// <summary>Whether the target's list answers every row at once and takes no search.</summary>
    public bool Whole { get; init; }

    /// <summary>
    /// Checks that <paramref name="target"/> can be chosen from a picker and reads what the picker needs: an entity of the same module, whose list searches (<c>q</c>), with a definition.
    /// The problem is the message of a command line that cannot work, with the one-line fix; nothing has been written when it is returned.
    /// </summary>
    /// <param name="moduleFolder">The module's folder under <c>src</c> (<c>Prefix.Module</c>).</param>
    /// <param name="module">The module's name.</param>
    /// <param name="referencing">The entity that holds the field.</param>
    /// <param name="field">The field, for the message.</param>
    /// <param name="target">The entity the field points at.</param>
    public static (ReferenceTarget? Target, string? Problem) Read(string moduleFolder, string module, string referencing, string field, string target)
    {
        if (string.Equals(target, referencing, StringComparison.Ordinal))
        {
            return (null, $"{field} is ref={target} in {referencing} itself: an entity cannot pick from its own list yet (its screens do not exist before the entity does); use a plain guid field");
        }

        var endpoints = Path.Combine(moduleFolder, Path.GetFileName(moduleFolder) + ".Api", target + "Endpoints.cs");
        if (!File.Exists(endpoints))
        {
            return (null, $"{field} is ref={target}, and the module {module} has no entity {target} ({endpoints} does not exist): ref= names an entity of the same module, so add it first (eolent entity add {target} --module {module})");
        }

        // A line of code, not of a comment: the spec of the list declares it (Searchable = true,).
        if (!File.ReadAllLines(endpoints).Any(static line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal) && line.Contains("Searchable = true", StringComparison.Ordinal)))
        {
            return (null, $"{field} is ref={target}, and the list of {target} does not search ({endpoints} does not declare Searchable = true), so a picker could only show its first page: give the list the search that `entity add` writes now (the spec's q), or leave the field a plain guid");
        }

        // An entity made before definitions were written has none: the same entity add again writes it (its own files are already the same and are skipped).
        return WebDefinition.Target(moduleFolder, target) is { } defined
            ? (defined, null)
            : (null, $"{field} is ref={target}, and {target} has no definition for the web project ({WebDefinition.PathOf(moduleFolder, target)} does not exist): run `eolent entity add {target} --module {module}` again with the fields it was made with, which writes it, then this command");
    }

    /// <summary>Resolves every <c>ref=</c> field of an entity (by field name), or the first problem.</summary>
    public static (IReadOnlyDictionary<string, ReferenceTarget> Targets, string? Problem) ReadAll(string moduleFolder, string module, EntityDefinition entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var targets = new Dictionary<string, ReferenceTarget>(StringComparer.Ordinal);
        foreach (var field in entity.Fields)
        {
            if (field.Reference is null)
            {
                continue;
            }

            var (found, problem) = Read(moduleFolder, module, entity.Name, field.Name, field.Reference);
            if (found is null)
            {
                return (targets, problem);
            }

            targets[field.Name] = found;
        }

        return (targets, null);
    }
}

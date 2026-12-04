using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Eolent.Cli;

/// <summary>
/// The entity a <c>ref=Entity</c> field points at, as the screens of the referencing entity need it: where its list and its record are in the API and which field names a row. They are read from what
/// <c>entity add --ui</c> wrote for the target (its backend endpoints and its page), not guessed from the name, because the plural and the display field are the target's own choices (docs/plans/entity-reference-picker.md).
/// </summary>
/// <param name="Entity">The target's name (<c>Ticket</c>).</param>
/// <param name="Plural">The path of its list under <c>/api/v1</c> (<c>tickets</c>).</param>
/// <param name="IdParam">The name of the id in the path of its record (<c>ticketId</c>).</param>
/// <param name="Display">The wire name of the field that names a row (<c>title</c>).</param>
internal sealed partial record ReferenceTarget(string Entity, string Plural, string IdParam, string Display)
{
    /// <summary>The file of the picker of this entity, next to the screens of the module (<c>ticket-picker.tsx</c>).</summary>
    public string PickerFile => WebEntityGenerator.Kebab(Entity) + "-picker.tsx";

    /// <summary>The name of the picker component (<c>TicketPicker</c>).</summary>
    public string Component => Entity + "Picker";

    [GeneratedRegex("client\\.get\\(\"/api/v1/(?<plural>[a-z0-9]+)\", \\{ query: \\{ limit: 25", RegexOptions.CultureInvariant)]
    private static partial Regex ListCall();

    [GeneratedRegex("<CardTitle as=\"h2\">\\{textOf\\(\\w+\\.(?<display>\\w+)\\)\\}</CardTitle>", RegexOptions.CultureInvariant)]
    private static partial Regex Title();

    /// <summary>
    /// Checks that <paramref name="target"/> can be chosen from a picker and reads what the picker needs: an entity of the same module, whose list searches (<c>q</c>), with screens written by <c>entity add --ui</c>.
    /// The problem is the message of a command line that cannot work, with the one-line fix; nothing has been written when it is returned.
    /// </summary>
    /// <param name="moduleFolder">The module's folder under <c>src</c> (<c>Prefix.Module</c>).</param>
    /// <param name="webModuleFolder">The module's folder of the web project (<c>web/src/modules/tracker</c>).</param>
    /// <param name="module">The module's name.</param>
    /// <param name="referencing">The entity that holds the field.</param>
    /// <param name="field">The field, for the message.</param>
    /// <param name="target">The entity the field points at.</param>
    public static (ReferenceTarget? Target, string? Problem) Read(string moduleFolder, string webModuleFolder, string module, string referencing, string field, string target)
    {
        if (string.Equals(target, referencing, StringComparison.Ordinal))
        {
            return (null, $"{field} is ref={target} in {referencing} itself: an entity cannot pick from its own list yet (its screens do not exist before the entity does); use a plain guid field");
        }

        var endpoints = Path.Combine(moduleFolder, Path.GetFileName(moduleFolder) + ".Api", target + "Endpoints.cs");
        if (!File.Exists(endpoints))
        {
            return (null, $"{field} is ref={target}, and the module {module} has no entity {target} ({endpoints} does not exist): ref= names an entity of the same module, so add it first (eolent entity add {target} --module {module} --ui)");
        }

        // A line of code, not of a comment: the spec of the list declares it (Searchable = true,).
        if (!File.ReadAllLines(endpoints).Any(static line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal) && line.Contains("Searchable = true", StringComparison.Ordinal)))
        {
            return (null, $"{field} is ref={target}, and the list of {target} does not search ({endpoints} does not declare Searchable = true), so a picker could only show its first page: give the list the search that `entity add` writes now (the spec's q), or leave the field a plain guid");
        }

        // The target's definition (entity add writes it since 0.2.0-alpha.6) names its API path, id parameter and naming field; an entity made before that is read from its page, as before.
        if (WebDefinition.Target(moduleFolder, target) is { } defined)
        {
            return (defined, null);
        }

        var page = Path.Combine(webModuleFolder, WebEntityGenerator.Kebab(target) + ".tsx");
        if (!File.Exists(page))
        {
            return (null, $"{field} is ref={target}, and the screens of {target} are not in the web project ({page} does not exist): the picker is made from them, so write them first (eolent entity add {target} --module {module} --ui)");
        }

        var text = File.ReadAllText(page);
        var list = ListCall().Match(text);
        var title = Title().Match(text);
        if (!list.Success || !title.Success)
        {
            return (null, $"{page} is not the page `entity add --ui` writes (its list call or its title was not found), so the picker of {target} cannot be made from it; write the picker by hand with EntityPicker (@eolent/shell/forms) or leave {field} a plain guid");
        }

        var plural = list.Groups["plural"].Value;
        var id = Regex.Match(text, "\"/api/v1/" + Regex.Escape(plural) + "/\\{(?<id>\\w+)\\}\"", RegexOptions.CultureInvariant);
        return id.Success
            ? (new ReferenceTarget(target, plural, id.Groups["id"].Value, title.Groups["display"].Value), null)
            : (null, $"{page} does not read a {target} by id, so the picker cannot show the chosen one's name; write the picker by hand with EntityPicker or leave {field} a plain guid");
    }

    /// <summary>Resolves every <c>ref=</c> field of an entity (by field name), or the first problem.</summary>
    public static (IReadOnlyDictionary<string, ReferenceTarget> Targets, string? Problem) ReadAll(string moduleFolder, string webModuleFolder, string module, EntityDefinition entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var targets = new Dictionary<string, ReferenceTarget>(StringComparer.Ordinal);
        foreach (var field in entity.Fields)
        {
            if (field.Reference is null)
            {
                continue;
            }

            var (found, problem) = Read(moduleFolder, webModuleFolder, module, entity.Name, field.Name, field.Reference);
            if (found is null)
            {
                return (targets, problem);
            }

            targets[field.Name] = found;
        }

        return (targets, null);
    }
}

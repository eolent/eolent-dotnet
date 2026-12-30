using System.IO;
using System.Text.RegularExpressions;

namespace Eolent.Cli;

/// <summary>
/// Where an entity's list and record are in the API. A new entity's path is its plural in lower case with a hyphen between the words (<c>work-items</c>, spec/api-conventions.md section 2) and the id of a record
/// is a camelCase name (<c>workItemId</c>). An entity that exists keeps the path its own endpoints have: applications made by an earlier release have <c>workitems</c> and <c>workitemId</c>.
/// </summary>
/// <param name="Segment">The segment of the list under <c>/api/v1</c>.</param>
/// <param name="IdParam">The name of the id in the path of a record.</param>
internal sealed partial record ApiRoute(string Segment, string IdParam)
{
    // Where a word of a PascalCase name begins: after a small letter or a digit, and before the last capital of an abbreviation (VATRate is VAT and Rate), whose plural stays with it (APIs is one word). The module template has the same expression.
    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])(?![A-Z]s(?![a-z]))")]
    private static partial Regex Boundary();

    [GeneratedRegex("Map(?:Get|Post|Patch|Put|Delete)\\(\\s*\"/api/v1/(?<segment>[a-z0-9-]+)(?:/\\{(?<id>[A-Za-z0-9]+)\\})?")]
    private static partial Regex Mapping();

    /// <summary>The path segment of a new entity with this plural.</summary>
    public static string SegmentOf(string plural) => Boundary().Replace(plural, "-").ToLowerInvariant();

    /// <summary>The id parameter of a new entity of this name.</summary>
    public static string IdParamOf(string entity)
    {
        var head = Boundary().Split(entity)[0];
        return head.ToLowerInvariant() + entity[head.Length..] + "Id";
    }

    /// <summary>The route of <paramref name="entity"/> as its endpoints map it, or the route of a new one when the module has no endpoints of it.</summary>
    /// <param name="apiFolder">The folder of the module's Api project.</param>
    /// <param name="entity">The entity's name.</param>
    /// <param name="plural">Its plural.</param>
    public static ApiRoute Of(string apiFolder, string entity, string plural)
    {
        var file = Path.Combine(apiFolder, entity + "Endpoints.cs");
        return Read(File.Exists(file) ? File.ReadAllText(file) : string.Empty, entity, plural);
    }

    /// <summary>The same, from the text of the endpoints.</summary>
    public static ApiRoute Read(string endpoints, string entity, string plural)
    {
        string? segment = null;
        foreach (Match match in Mapping().Matches(endpoints))
        {
            segment ??= match.Groups["segment"].Value;
            if (match.Groups["id"].Success && match.Groups["segment"].Value == segment)
            {
                return new ApiRoute(segment, match.Groups["id"].Value);
            }
        }

        return segment is null || segment == SegmentOf(plural) ? new ApiRoute(SegmentOf(plural), IdParamOf(entity)) : new ApiRoute(segment, entity.ToLowerInvariant() + "Id");
    }
}

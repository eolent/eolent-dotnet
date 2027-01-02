using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Eolent.Cli;

/// <summary>
/// A <c>ref=Module.Entity</c> field: the id of an add-on's record (the customer's company, a line's product). The backend keeps it as a plain guid, with no check of the row (ADR-0009: a module that has to check it
/// depends on the add-on's Contracts and does so in its own code); the screens show the record's name and choose it with a picker, through the add-on's API, which the host serves.
/// </summary>
internal static class AddOnReference
{
    /// <summary>The first @eolent/web whose screens know <c>readPermission</c>, <c>page</c> and <c>whole</c> of a reference's target.</summary>
    public const string FirstWebVersion = "0.2.0-alpha.21";

    /// <summary>The records of the add-ons that a field can name, by <c>Module.Entity</c>, as their APIs serve them.</summary>
    public static readonly IReadOnlyDictionary<string, ReferenceTarget> Known = new Dictionary<string, ReferenceTarget>(StringComparer.Ordinal)
    {
        ["Parties.Company"] = new("Company", "Companies", "companies", "companyId", "name", Module: "Parties"),
        // The products are a short list that answers every row, and they have no page of one product.
        ["Invoicing.Product"] = new("Product", "Products", "products", "productId", "name", Module: "Invoicing") { ReadPermission = "Invoicing.Catalog.Read", Page = false, Whole = true },
    };

    /// <summary>Why the add-on references among <paramref name="fields"/> cannot be used, or null. Nothing has been written when it is returned.</summary>
    /// <param name="root">The application's root.</param>
    /// <param name="api">The module's Api project folder.</param>
    /// <param name="entity">The entity that holds the fields.</param>
    /// <param name="fields">Its fields.</param>
    /// <param name="screens">Whether the command writes screens.</param>
    public static string? Problem(string root, string api, string entity, IReadOnlyList<EntityField> fields, bool screens)
    {
        foreach (var field in fields.Where(static f => f.AddOn is not null))
        {
            var target = Known[field.AddOn!];
            if (entity == target.Entity || File.Exists(Path.Combine(api, target.Entity + "Endpoints.cs")))
            {
                return $"{field.Name} is ref={field.AddOn}, and the module has an entity {target.Entity} of its own: their screens would have one name; use a plain guid field, or keep the field in another module";
            }

            if (!screens)
            {
                continue;
            }

            var host = HostWiring.FindHostProject(root, out _);
            var program = host is null ? null : Path.Combine(Path.GetDirectoryName(host)!, "Program.cs");
            if (program is null || !File.Exists(program) || LoadAddOns.Installed(File.ReadAllText(program)).TrueForAll(a => a.Name != target.Module))
            {
                return $"{field.Name} is ref={field.AddOn}, and the screens read it through the API of {target.Module}, which the host does not register: add the {target.Module} add-on to the host first (modules.AddModule(new {target.Module}Module()) in its Program.cs), or leave out --ui";
            }

            var version = WebTool.ApplicationVersion(root);
            if (WebTool.Environment("EOLENT_WEB_PACKAGE") is not { Length: > 0 } && WebTool.IsOlder(version, FirstWebVersion))
            {
                return $"{field.Name} is ref={field.AddOn}, and the screens of this application's @eolent/web ({version}) do not know an add-on's record: raise EolentVersion in Directory.Packages.props to {FirstWebVersion} or later, or leave out --ui";
            }
        }

        return null;
    }
}

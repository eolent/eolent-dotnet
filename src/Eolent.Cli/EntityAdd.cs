using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Eolent.Cli;

public sealed partial class CliApp
{
    private static async Task<string?> EntityAddAsync(Session session, Args args)
    {
        var problem = Check(args, ["module", "plural", "field", "prefix"], 3);
        if (problem is not null)
        {
            return problem;
        }

        var name = args.Positional[2];
        var plural = args.Get("plural") ?? name + "s";
        if (!PascalName().IsMatch(name) || !PascalName().IsMatch(plural))
        {
            return "give the entity name and --plural as one word starting with a capital letter (letters and digits only)";
        }

        var (fields, fieldProblem) = EntityDefinition.ParseFields(args.GetAll("field"));
        if (fieldProblem is not null)
        {
            return fieldProblem;
        }

        if (fields.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            return $"the field \"{name}\" has the name of the entity, which C# does not allow for a member; choose another name";
        }

        var root = HostWiring.FindRoot(session.WorkingDirectory);
        if (root is null)
        {
            return "no solution file found here or above; run the command inside an application (eolent new)";
        }

        var (moduleFolder, prefix, module, moduleProblem) = FindModule(root, session.WorkingDirectory, args.Get("module"), args.Get("prefix"));
        if (moduleProblem is not null)
        {
            return moduleProblem;
        }

        var ns = prefix + "." + module;
        var api = Path.Combine(moduleFolder, ns + ".Api");
        var moduleClass = Path.Combine(api, module + "Module.cs");
        var endpoints = Path.Combine(api, module + "Endpoints.cs");
        var manifest = Path.Combine(api, "module.json");
        var missing = new[] { moduleClass, endpoints, manifest }.FirstOrDefault(static p => !File.Exists(p));
        if (missing is not null)
        {
            session.Fail($"{missing} does not exist: this does not look like a module made from the eolent-module template.");
            return null;
        }

        var entity = new EntityDefinition(name, plural, fields);
        var files = EntityGenerator.Files(prefix, module, entity).Select(f => (Path: Path.GetFullPath(Path.Combine(moduleFolder, f.Path)), f.Text)).ToList();
        var differing = files.FirstOrDefault(f => Session.Differs(f.Path, f.Text));
        if (differing.Path is not null)
        {
            session.Fail($"the entity already exists with another definition: {differing.Path} differs from what this command would write. Change it by hand, or delete the entity's files and run the command again.");
            return null;
        }

        foreach (var (path, text) in files)
        {
            session.WriteFile(path, text);
        }

        session.Edit(moduleClass, "register " + name, code => ModuleWiring.AddRegistration(code, name));
        session.Edit(endpoints, "map the operations of " + name, code => ModuleWiring.AddEndpointMapping(code, name, module));
        session.Edit(manifest, "the entity and its permissions", json => ModuleWiring.AddToManifest(json, module, name, plural));
        if (session.Failed)
        {
            return null;
        }

        // The operations of the manifest come from the endpoints: the manifest test rewrites them (and fails by design when it did), a build makes the module carry the new manifest, and the tests decide.
        var tests = Path.Combine(root, "tests", ns + ".Tests", ns + ".Tests.csproj");
        if (!File.Exists(tests))
        {
            session.Skip("run", tests, "the module's test project was not found: run its tests with EOLENT_UPDATE_MANIFESTS=1, build, and run them again to write the operations into module.json");
        }
        else
        {
            var environment = new Dictionary<string, string> { ["EOLENT_UPDATE_MANIFESTS"] = "1" };
            if (await session.RunExpectingAsync(root, "dotnet", environment, "module.json was rewritten", "test", tests).ConfigureAwait(false)
                && await session.RunAsync(root, "dotnet", "build", tests).ConfigureAwait(false))
            {
                await session.RunAsync(root, "dotnet", "test", tests, "--no-build").ConfigureAwait(false);
            }
        }

        if (!session.Failed)
        {
            session.Next.Add("eolent migrations add Add" + name);
        }

        return null;
    }

    private static (string Folder, string Prefix, string Module, string? Problem) FindModule(string root, string workingDirectory, string? module, string? prefix)
    {
        var src = Path.Combine(root, "src");
        var candidates = Directory.Exists(src)
            ? Directory.EnumerateDirectories(src).Where(static d => Directory.EnumerateDirectories(d, "*.Domain").Any()).ToList()
            : [];
        if (module is null)
        {
            // Inside a module folder the module is the one that holds the working directory.
            var inside = candidates.FirstOrDefault(c => Path.GetFullPath(workingDirectory).StartsWith(Path.GetFullPath(c) + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.GetFullPath(workingDirectory) == Path.GetFullPath(c));
            if (inside is null)
            {
                return ("", "", "", "give --module (the module to add the entity to), or run the command inside the module's folder");
            }

            var inName = Path.GetFileName(inside);
            var dot = inName.IndexOf('.', StringComparison.Ordinal);
            return (inside, inName[..dot], inName[(dot + 1)..], null);
        }

        var matches = candidates.Where(c => Path.GetFileName(c).EndsWith("." + module, StringComparison.Ordinal) && (prefix is null || Path.GetFileName(c) == prefix + "." + module)).ToList();
        if (matches.Count == 0)
        {
            return ("", "", "", $"no module \"{module}\" under src (a folder Prefix.{module} with its layer projects); create it with: eolent module add {module} --entity <Entity>");
        }

        if (matches.Count > 1)
        {
            return ("", "", "", $"more than one module is called \"{module}\"; choose with --prefix");
        }

        var folderName = Path.GetFileName(matches[0]);
        return (matches[0], folderName[..^(module.Length + 1)], module, null);
    }
}

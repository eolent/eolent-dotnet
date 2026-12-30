using System;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace Eolent.Cli.Db;

/// <summary>
/// The SQL Server driver, taken from the built application. The tool itself does not carry it: it brings two Microsoft-licensed binaries that Eolent accepts only in the optional SQL Server package (hub ADR 0005), which an
/// application references when it uses SQL Server. So the driver that reads the database is the one the application was built with.
/// </summary>
internal static class SqlServerDriver
{
    private const string Assembly = "Microsoft.Data.SqlClient";

    public const string HowTo = "build an application that references Eolent.Kernel.Data.SqlServer and run the command in its folder, or name its built assembly with --driver <path>/<Host>.dll";

    /// <summary>The newest built application below a folder that has the driver; null when there is none.</summary>
    public static string? Find(string folder)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 8 };
        return Directory.EnumerateFiles(folder, "*.runtimeconfig.json", options)
            .Where(f => f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .Select(f => f[..^".runtimeconfig.json".Length])
            .Where(f => File.Exists(f + ".dll") && File.Exists(f + ".deps.json") && File.ReadAllText(f + ".deps.json").Contains("\"" + Assembly + "/", StringComparison.Ordinal))
            .Select(f => f + ".dll")
            .OrderByDescending(File.GetLastWriteTimeUtc).ThenBy(f => f, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    public static DbProviderFactory Load(string host)
    {
        if (!File.Exists(host))
        {
            throw new ImportException($"there is no built application at {host}: {HowTo}");
        }

        var resolver = new AssemblyDependencyResolver(host);
        var context = new AssemblyLoadContext("eolent-sqlserver-driver");
        context.Resolving += (loading, name) => resolver.ResolveAssemblyToPath(name) is { } path ? loading.LoadFromAssemblyPath(path) : SharedFramework(loading, name.Name!);
        context.ResolvingUnmanagedDll += (_, name) => resolver.ResolveUnmanagedDllToPath(name) is { } path ? NativeLibrary.Load(path) : IntPtr.Zero;
        var driver = resolver.ResolveAssemblyToPath(new System.Reflection.AssemblyName(Assembly))
            ?? throw new ImportException($"{host} does not have the SQL Server driver: {HowTo}");
        var factory = context.LoadFromAssemblyPath(driver).GetType(Assembly + ".SqlClientFactory")?.GetField("Instance")?.GetValue(null);
        return factory as DbProviderFactory ?? throw new ImportException($"the SQL Server driver beside {host} could not be loaded");
    }

    // A web application takes some of the driver's dependencies from ASP.NET Core's shared framework, which the tool does not run on.
    private static System.Reflection.Assembly? SharedFramework(AssemblyLoadContext context, string name)
    {
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var shared = Path.GetFullPath(Path.Combine(runtime, "..", "..", "Microsoft.AspNetCore.App"));
        var path = Directory.Exists(shared)
            ? Directory.GetDirectories(shared, Environment.Version.Major + ".*").OrderByDescending(d => Version.TryParse(Path.GetFileName(d).Split('-')[0], out var v) ? v : new Version())
                .Select(d => Path.Combine(d, name + ".dll")).FirstOrDefault(File.Exists)
            : null;
        return path is null ? null : context.LoadFromAssemblyPath(path);
    }
}

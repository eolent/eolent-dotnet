using System;
using System.Collections.Generic;
using System.Linq;

namespace Eolent.Cli;

/// <summary>
/// The names of an entity whose generated code does not compile in an application, where warnings are errors: they are refused before anything is written.
/// The lists come from generating entities of these names and building them.
/// </summary>
internal static class EntityNames
{
    // The types of .NET, ASP.NET Core, Entity Framework, xunit and the kernel that the generated code names beside the entity.
    private static readonly HashSet<string> Types = new(StringComparer.Ordinal)
    {
        "Action", "Activator", "AppContext", "Array", "Assert", "AsyncCallback", "BitConverter", "Buffer", "CancellationToken", "Console", "Convert", "CultureInfo", "DateOnly",
        "DateTime", "DateTimeOffset", "DbContext", "DbFunctions", "Endpoint", "EntityState", "Enumerable", "Environment", "EolentDbContext", "GC", "Guid", "Half", "HttpContext",
        "HttpRequest", "IAsyncLifetime", "IDisposable", "IResult", "Index", "Int128", "Interlocked", "JsonSerializer", "Lock", "Math", "ModelBuilder", "Monitor", "Nullable",
        "Parallel", "Queryable", "Random", "Range", "Record", "Results", "Route", "RouteGroupBuilder", "Semaphore", "StatusCodes", "StringComparer", "StringComparison", "Task",
        "Thread", "TimeSpan", "Timeout", "Timer", "Tuple", "Type", "TypedResults", "Uri", "ValueTask", "ValueTuple", "WebApplication",
    };

    // CA1716 compares without case (Visual Basic does), so these are refused in any spelling.
    private static readonly HashSet<string> Keywords = new(
        ("abstract addhandler addressof alias and andalso as auto base bool boolean break byref byte byval call case catch cbool char checked class const continue date decimal declare default " +
        "delegate delete dim directcast do double each else elseif end enum erase error event exit explicit extern false finally fixed float for foreach friend function get gettype global gosub " +
        "goto handles if implements implicit imports in inherits inline int integer interface internal is isnot let lib like lock long loop me mod module mustinherit mustoverride mybase myclass " +
        "namespace narrowing new next not nothing notinheritable notoverridable null nullptr object of on operator option optional or orelse out overloads overridable override overrides " +
        "paramarray params partial private property protected public raiseevent readonly redim ref register rem removehandler resume return sbyte sealed select set shadows shared short signed " +
        "single sizeof stackalloc static step stop string struct structure sub switch synclock template then this throw to true try trycast typedef typeof uint uinteger ulong unchecked union " +
        "unsafe unsigned ushort using variant virtual void volatile wend when while widening with withevents writeonly xor").Split(' '),
        StringComparer.OrdinalIgnoreCase);

    // CA1720.
    private static readonly HashSet<string> TypeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bool", "boolean", "byte", "char", "decimal", "double", "float", "int", "int16", "int32", "int64", "integer", "long", "object", "pointer", "ptr", "sbyte", "short", "single", "string",
        "uint", "uint16", "uint32", "uint64", "uinteger", "ulong", "ushort",
    };

    // CA1711.
    private static readonly string[] Suffixes = ["Attribute", "Collection", "Delegate", "Dictionary", "Enum", "EventArgs", "EventHandler", "Exception", "Ex", "Impl", "New", "Permission", "Queue", "Stack", "Stream"];

    // The members of every entity: C# does not allow a member with the name of its type.
    private static readonly HashSet<string> Members = new(StringComparer.Ordinal) { "CreatedAt", "CreatedBy", "DeletedAt", "DeletedBy", "Id", "LegacyId", "TenantId", "UpdatedAt", "UpdatedBy", "Version" };

    private static readonly string[] Namespaces = ["Api", "Application", "Contracts", "Domain", "Eolent", "Infrastructure", "Microsoft", "System"];

    /// <summary>Why <paramref name="entity"/> cannot be the name of an entity of the module <paramref name="prefix"/>.<paramref name="module"/>, or null when it can.</summary>
    public static string? Problem(string entity, string prefix, string module)
    {
        var reason = Types.Contains(entity) ? "the generated code uses a type of this name"
            : Namespaces.Contains(entity, StringComparer.Ordinal) || entity == module || prefix.Split('.').Contains(entity, StringComparer.Ordinal) ? "it is the name of a namespace of the generated code"
            : Members.Contains(entity) ? "it is the name of a property that every entity has"
            : TypeNames.Contains(entity) ? "it names a type (rule CA1720)"
            : Keywords.Contains(entity) ? "it is a keyword of a .NET language (rule CA1716)"
            : Suffixes.FirstOrDefault(s => entity.EndsWith(s, StringComparison.Ordinal)) is { } suffix ? $"it ends in {suffix} (rule CA1711)"
            : null;
        return reason is null ? null : $"an entity cannot be named {entity}: {reason}, and the application would not build; choose another name";
    }
}

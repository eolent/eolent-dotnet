using System;
using System.Collections.Generic;
using System.Linq;

namespace Eolent.Kernel.Errors;

/// <summary>
/// An error with a stable code and an HTTP status, raised anywhere in a use case and turned into a problem details response
/// (spec/error-format.md) by the problem-details middleware. <see cref="Exception.Message"/> is for logs only and is never sent to a client.
/// </summary>
public class EolentException : Exception
{
    private static readonly IReadOnlyDictionary<string, object?> NoArguments = new Dictionary<string, object?>();

    /// <summary>Creates an error with <paramref name="code"/> (for example <c>Identity.Users.EmailTaken</c>) and <paramref name="status"/>.</summary>
    /// <param name="code">A code of the grammar of spec/error-format.md section 3: a module code, or an <c>Eolent.*</c> platform code.</param>
    /// <param name="status">The HTTP status, 400 to 599.</param>
    /// <param name="arguments">The named arguments of the code's messages, sent as extension properties of the problem (for example <c>email</c>). Never put a secret in them.</param>
    public EolentException(string code, int status, IReadOnlyDictionary<string, object?>? arguments = null)
        : base($"{code} ({status})")
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        ArgumentOutOfRangeException.ThrowIfLessThan(status, 400);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(status, 599);
        Code = code;
        Status = status;
        Arguments = arguments ?? NoArguments;
    }

    /// <summary>For subclasses: an error with a fixed code and status and a message for the log.</summary>
    protected EolentException(string code, int status, string message)
        : base(message)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        Code = code;
        Status = status;
        Arguments = NoArguments;
    }

    /// <summary>For subclasses: an error with a fixed code and status, a message for the log and its cause.</summary>
    protected EolentException(string code, int status, string message, Exception innerException)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        Code = code;
        Status = status;
        Arguments = NoArguments;
    }

    /// <summary>Creates an unexpected error; it is answered as <c>Eolent.Internal</c>.</summary>
    public EolentException()
        : this("Eolent.Internal", 500)
    {
    }

    /// <summary>Creates an unexpected error with a message for the log.</summary>
    public EolentException(string message)
        : base(message)
    {
        Code = "Eolent.Internal";
        Status = 500;
        Arguments = NoArguments;
    }

    /// <summary>Creates an unexpected error with a message for the log and its cause.</summary>
    public EolentException(string message, Exception innerException)
        : base(message, innerException)
    {
        Code = "Eolent.Internal";
        Status = 500;
        Arguments = NoArguments;
    }

    /// <summary>The stable error code.</summary>
    public string Code { get; }

    /// <summary>The HTTP status.</summary>
    public int Status { get; }

    /// <summary>The named arguments of the messages of <see cref="Code"/>.</summary>
    public IReadOnlyDictionary<string, object?> Arguments { get; }

    private static Dictionary<string, object?> ToDictionary((string Name, object? Value)[] arguments)
    {
        // A repeated name keeps the last value: building an error must never throw a second error.
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in arguments)
        {
            result[name] = value;
        }

        return result;
    }

    /// <summary><c>404 Eolent.NotFound</c>: the resource does not exist or is not visible to the caller (including a resource of another tenant).</summary>
    public static EolentException NotFound() => new("Eolent.NotFound", 404);

    /// <summary><c>403 Eolent.Forbidden</c>: the caller lacks the permission. The code does not say which permission.</summary>
    public static EolentException Forbidden() => new("Eolent.Forbidden", 403);

    /// <summary><c>401 Eolent.Unauthenticated</c>.</summary>
    public static EolentException Unauthenticated() => new("Eolent.Unauthenticated", 401);

    /// <summary><c>428 Eolent.PreconditionRequired</c>: the operation needs an <c>If-Match</c> header and the request has none.</summary>
    public static EolentException PreconditionRequired() => new("Eolent.PreconditionRequired", 428);

    /// <summary><c>412 Eolent.PreconditionFailed</c>: <c>If-Match</c> does not match the current version of the resource, or the resource changed while the request was being handled.</summary>
    public static EolentException PreconditionFailed() => new("Eolent.PreconditionFailed", 412);

    /// <summary><c>422 Eolent.IdempotencyKeyReuse</c>: the <c>Idempotency-Key</c> was used with a different request.</summary>
    public static EolentException IdempotencyKeyReuse() => new("Eolent.IdempotencyKeyReuse", 422);

    /// <summary><c>409 Eolent.ExternallyManaged</c>: the deployment takes grants from an external source, so roles, their grants and role assignments are not changed here (hub ADR 0016).</summary>
    public static EolentException ExternallyManaged() => new("Eolent.ExternallyManaged", 409);

    /// <summary>A module error with its named message arguments.</summary>
    public static EolentException Of(string code, int status, params (string Name, object? Value)[] arguments)
        => new(code, status, ToDictionary(arguments));
}

/// <summary><c>503 Eolent.Unavailable</c>: a dependency (the database) failed in a way that may pass, and the retries of the data layer are used up. The cause is kept for the log; the client is asked to try again.</summary>
public sealed class EolentUnavailableException : EolentException
{
    /// <summary>Creates the exception.</summary>
    public EolentUnavailableException(string message, Exception innerException)
        : base("Eolent.Unavailable", 503, message, innerException)
    {
    }

    /// <summary>Creates the exception.</summary>
    public EolentUnavailableException()
        : base("Eolent.Unavailable", 503, "A dependency is temporarily unavailable.")
    {
    }

    /// <summary>Creates the exception.</summary>
    public EolentUnavailableException(string message)
        : base("Eolent.Unavailable", 503, message)
    {
    }
}

/// <summary>
/// <c>412 Eolent.PreconditionFailed</c> raised by the data layer when a save lost a race against a concurrency token: the row was changed or deleted after this unit of work read it. It answers like the plain
/// <see cref="EolentException.PreconditionFailed"/> (same code, status and body); the type lets a caller that has no precondition of its own tell a lost race from a stale <c>If-Match</c> and repeat the use case
/// (<c>ConflictRetry</c> in <c>Eolent.Kernel.Data</c>). <c>CheckIfMatch</c> keeps throwing the plain exception, so a client's own stale tag is never retried.
/// </summary>
public sealed class ConcurrencyConflictException : EolentException
{
    /// <summary>Creates the exception; the cause (the provider's concurrency exception) is kept for the log and never sent to a client.</summary>
    public ConcurrencyConflictException(string message, Exception innerException)
        : base("Eolent.PreconditionFailed", 412, message, innerException)
    {
    }
}

/// <summary>One violation of a validation error (spec/error-format.md section 4).</summary>
/// <param name="Code">The violated rule: <c>Eolent.Validation.Required</c> or a module code.</param>
/// <param name="BodyPath">A JSON Pointer (RFC 6901) to the offending value in the request body, or null; sent as <c>pointer</c>.</param>
/// <param name="Parameter">The offending query parameter or header, or null. At most one of <paramref name="BodyPath"/> and <paramref name="Parameter"/> is set.</param>
/// <param name="Arguments">The named arguments of the item's message.</param>
public sealed record ValidationItem(string Code, string? BodyPath = null, string? Parameter = null, IReadOnlyDictionary<string, object?>? Arguments = null)
{
    /// <summary>The key of a warning that the caller may confirm (spec/warnings.md), sent as <c>confirm</c>; null for an error.</summary>
    public string? Confirm { get; init; }

    /// <summary>The value is missing.</summary>
    public static ValidationItem Required(string bodyPath) => new("Eolent.Validation.Required", bodyPath);

    /// <summary>The value has the wrong type or format.</summary>
    public static ValidationItem Invalid(string bodyPath) => new("Eolent.Validation.Invalid", bodyPath);

    /// <summary>A request parameter or header is not valid.</summary>
    public static ValidationItem InvalidParameter(string parameter) => new("Eolent.Validation.Invalid", null, parameter);
}

/// <summary><c>400 Eolent.Validation</c> with one item per violation.</summary>
public sealed class EolentValidationException : EolentException
{
    /// <summary>The most items a response lists (spec/error-format.md section 4); more are cut and the response says so.</summary>
    public const int MaxItems = 100;

    /// <summary>Creates the error. At least one item is required.</summary>
    public EolentValidationException(IReadOnlyList<ValidationItem> items)
        : base("Eolent.Validation", 400)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentOutOfRangeException.ThrowIfZero(items.Count);
        // Where the list is cut, the errors stay (spec/warnings.md section 2).
        Items = items.Any(static i => i.Confirm is not null) ? [.. items.OrderBy(static i => i.Confirm is null ? 0 : 1)] : items;
    }

    /// <summary>Creates the error with a message for the log.</summary>
    public EolentValidationException(string message)
        : base("Eolent.Validation", 400, message)
    {
        Items = [new ValidationItem("Eolent.Validation.Invalid")];
    }

    /// <summary>Creates the error with a message for the log and its cause.</summary>
    public EolentValidationException(string message, Exception innerException)
        : base("Eolent.Validation", 400, message, innerException)
    {
        Items = [new ValidationItem("Eolent.Validation.Invalid")];
    }

    /// <summary>Creates a valid-looking error for a single violation.</summary>
    public EolentValidationException()
        : this([new ValidationItem("Eolent.Validation.Invalid")])
    {
    }

    /// <summary>The violations.</summary>
    public IReadOnlyList<ValidationItem> Items { get; }
}

/// <summary>
/// <c>403 Eolent.PermissionNotHeld</c>: the caller may call the operation but asks it to give a permission, or a role with a permission, that the caller does not hold
/// (spec/permissions.md section 2, ADR 0011). One item per permission the caller does not hold; the response names the first of them in its detail.
/// </summary>
public sealed class EolentPermissionNotHeldException : EolentException
{
    /// <summary>The code of the error and of each of its items.</summary>
    public const string ErrorCode = "Eolent.PermissionNotHeld";

    /// <summary>Creates the error for the permissions the caller does not hold, in the order they are listed. At least one is required.</summary>
    /// <param name="permissions">The permissions that the caller does not hold.</param>
    /// <param name="pointers">For each permission, the JSON Pointer of the request body that it came from, or null for a permission that comes from a role (an assignment).</param>
    public EolentPermissionNotHeldException(IReadOnlyList<string> permissions, IReadOnlyList<string?>? pointers = null)
        : base(ErrorCode, 403, new Dictionary<string, object?> { ["permission"] = permissions.Count > 0 ? permissions[0] : null })
    {
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentOutOfRangeException.ThrowIfZero(permissions.Count);
        var items = new List<ValidationItem>(permissions.Count);
        for (var i = 0; i < permissions.Count; i++)
        {
            items.Add(new ValidationItem(ErrorCode, pointers?[i], null, new Dictionary<string, object?> { ["permission"] = permissions[i] }));
        }

        Items = items;
    }

    /// <summary>One item per permission that the caller does not hold.</summary>
    public IReadOnlyList<ValidationItem> Items { get; }
}

/// <summary>
/// <c>409 Eolent.RefusedByDatabase</c> (spec/error-format.md section 4b): a rule of an existing database, which another application owns, refused a write to a table of an imported entity, and nothing was written.
/// The answer says no more than that. The database's message is not kept: it may hold the values that were sent.
/// </summary>
public sealed class DatabaseRefusedException : EolentException
{
    /// <summary>Creates the exception.</summary>
    public DatabaseRefusedException(string errorCode, string? tableName, string? constraintName)
        : base("Eolent.RefusedByDatabase", 409, $"The existing database refused a write: error {errorCode}, constraint {constraintName ?? "(not given)"}, table {tableName ?? "(not given)"}.")
    {
        ErrorCode = errorCode;
        TableName = tableName;
        ConstraintName = constraintName;
    }

    /// <summary>Creates the exception.</summary>
    public DatabaseRefusedException()
        : this("(not given)", null, null)
    {
    }

    /// <summary>Creates the exception.</summary>
    public DatabaseRefusedException(string message)
        : base("Eolent.RefusedByDatabase", 409, message)
    {
        ErrorCode = "(not given)";
    }

    /// <summary>Creates the exception.</summary>
    public DatabaseRefusedException(string message, Exception innerException)
        : base("Eolent.RefusedByDatabase", 409, message, innerException)
    {
        ErrorCode = "(not given)";
    }

    /// <summary>The database's code of the error: the SQLSTATE on PostgreSQL, the error number on SQL Server.</summary>
    public string ErrorCode { get; }

    /// <summary>The table, where the database names it apart from a text that may hold values.</summary>
    public string? TableName { get; }

    /// <summary>The constraint, where the database names it apart from a text that may hold values.</summary>
    public string? ConstraintName { get; }
}

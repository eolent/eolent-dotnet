using System;
using System.Collections.Generic;

namespace Eolent.Kernel.Load;

/// <summary>The load is refused as a whole: the mapping, the model, the key, the tenant or the source does not allow it. No message of it holds a value of a record.</summary>
public sealed class LoadRefusedException : Exception
{
    /// <summary>Creates the exception.</summary>
    public LoadRefusedException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public LoadRefusedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and its cause.</summary>
    public LoadRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    internal LoadRefusedException(IReadOnlyList<string> problems)
        : base("The load is refused: " + string.Join("; ", problems) + ".")
    {
        Problems = problems;
    }

    /// <summary>Every problem found.</summary>
    public IReadOnlyList<string> Problems { get; } = [];
}

/// <summary>
/// A run stopped. What the batches before committed stays, and the same command goes on. The message names what failed by its type or the database's code only, and says what to do: an error of a database can
/// repeat values, so neither its message nor the exception itself is kept (spec/load.md section 13).
/// </summary>
public sealed class LoadFailedException : Exception
{
    /// <summary>Creates the exception.</summary>
    public LoadFailedException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public LoadFailedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and its cause.</summary>
    public LoadFailedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Where the error was thrown, without its message; the commands print it with <c>--verbose</c>.</summary>
    public string? Trace { get; init; }
}

// One row cannot be stored: it is rejected and the run goes on.
internal sealed class LoadRowException(string code, string? field = null) : Exception(code)
{
    public string Code { get; } = code;

    public string? Field { get; } = field;

    // The writer left the row out: nothing is wrong with it, there is nothing to write (spec/load.md section 5.4).
    public bool LeftOut { get; init; }

    public const string Invalid = "Eolent.Validation.Invalid";

    public const string Required = "Eolent.Validation.Required";

    public const string Duplicate = "Eolent.Validation.Duplicate";

    public const string UnknownValue = "Eolent.Validation.UnknownValue";

    // The reference names an old row whose record was erased here: the mapping is right, and there is nothing to point to.
    public const string ReferenceErased = "Eolent.Load.ReferenceErased";
}

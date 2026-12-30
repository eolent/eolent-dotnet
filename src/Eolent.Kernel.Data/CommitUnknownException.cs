using System;

namespace Eolent.Kernel.Data;

/// <summary>The commit of a batch under <c>CommitOnce</c> failed and the database did not say that it refused it: it may have happened.</summary>
internal sealed class CommitUnknownException : Exception
{
    public CommitUnknownException()
    {
    }

    public CommitUnknownException(string message)
        : base(message)
    {
    }

    public CommitUnknownException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public CommitUnknownException(Exception innerException)
        : base("The commit may or may not have happened.", innerException)
    {
    }
}

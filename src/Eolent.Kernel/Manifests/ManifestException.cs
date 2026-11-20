using System;
using System.Collections.Generic;
using System.Linq;

namespace Eolent.Kernel.Manifests;

/// <summary>A manifest or a set of modules is not valid. <see cref="Problems"/> lists every problem found, not only the first.</summary>
public sealed class ManifestException : Exception
{
    /// <summary>Creates the exception for <paramref name="subject"/> with every problem found in it.</summary>
    public ManifestException(string subject, IReadOnlyList<string> problems)
        : base(Describe(subject, problems))
    {
        Subject = subject;
        Problems = problems;
    }

    /// <summary>Creates an exception with no problems listed.</summary>
    public ManifestException()
        : this("manifest", [])
    {
    }

    /// <summary>Creates an exception with one message.</summary>
    public ManifestException(string message)
        : base(message)
    {
        Subject = string.Empty;
        Problems = [message];
    }

    /// <summary>Creates an exception with one message and its cause.</summary>
    public ManifestException(string message, Exception innerException)
        : base(message, innerException)
    {
        Subject = string.Empty;
        Problems = [message];
    }

    /// <summary>What was being checked, for example the module name or the manifest's source.</summary>
    public string Subject { get; }

    /// <summary>Every problem found, each a sentence that names what is wrong.</summary>
    public IReadOnlyList<string> Problems { get; }

    private static string Describe(string subject, IReadOnlyList<string> problems)
    {
        return $"{subject} is not valid ({problems.Count} problem{(problems.Count == 1 ? string.Empty : "s")}):"
            + string.Concat(problems.Select(static problem => Environment.NewLine + "  - " + problem));
    }
}

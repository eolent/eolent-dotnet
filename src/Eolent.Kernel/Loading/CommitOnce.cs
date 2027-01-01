using System;
using System.Threading;

namespace Eolent.Kernel.Loading;

// While it is entered, a batch whose commit failed without the database refusing it is not run again. A load writes rows under ids that follow from the rows: run again after a commit that arrived, they would be
// refused for keys that are their own.
internal static class CommitOnce
{
    private static readonly AsyncLocal<bool> Entered = new();

    public static bool IsOn => Entered.Value;

    public static IDisposable Enter()
    {
        var before = Entered.Value;
        Entered.Value = true;
        return new Left(before);
    }

    private sealed class Left(bool before) : IDisposable
    {
        public void Dispose() => Entered.Value = before;
    }
}

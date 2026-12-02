using System;

// Attributes the Kinds fixtures use; they live outside that namespace so that the type rule's run on Kinds does not count them.
namespace Eolent.Architecture.Tests.Fixtures.Support;

[AttributeUsage(AttributeTargets.All)]
public sealed class TypeArgAttribute(Type type) : Attribute
{
    public Type Type { get; } = type;
}

[AttributeUsage(AttributeTargets.All)]
public sealed class ModeAttribute : Attribute
{
    public System.Net.Http.HttpCompletionOption Mode { get; set; }
}

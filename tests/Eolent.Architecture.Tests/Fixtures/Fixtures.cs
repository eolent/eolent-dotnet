using System.Net.Http;

namespace Eolent.Architecture.Tests.Fixtures.Bad
{
    /// <summary>A type that depends on a namespace the rules ban, to prove the type rule notices it.</summary>
    public sealed class UsesHttp
    {
        public HttpClient? Client { get; set; }
    }
}

namespace Eolent.Architecture.Tests.Fixtures.Good
{
    public sealed class PlainType
    {
        public string? Name { get; set; }
    }
}

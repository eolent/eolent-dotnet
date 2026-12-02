using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using Eolent.Architecture.Tests.Fixtures.Support;

// One type per way of depending on a namespace; each must be found by the type rule (see RuleTests).
namespace Eolent.Architecture.Tests.Fixtures.Kinds;

#pragma warning disable CA1822, CA1051, CA1812, CA1852, CA1815, CA1716, CA1034, CA1003, CA1711, CA1050, CS0067, CA1062, CA2000, CA1307, CA2201
    [TypeArg(typeof(HttpClient))] public sealed class FromAttributeTypeof { }
    [Mode(Mode = HttpCompletionOption.ResponseHeadersRead)] public sealed class FromAttributeEnum { }
    public sealed class FromParameterAttribute { public int Run([TypeArg(typeof(HttpClient))] int id) => id; }
    [TypeArg(typeof(HttpClient[]))] public sealed class FromAttributeArray { }
    [TypeArg(typeof(List<HttpClient>))] public sealed class FromAttributeGeneric { }
    [SmallThenType(SmallMode.Some, typeof(HttpClient))] public sealed class FromAttributeByteEnum { }
    public sealed class FromBase : HttpClient { }
    public sealed class FromInterface : IEquatable<HttpClient> { public bool Equals(HttpClient? other) => false; }
    public sealed class FromField { private readonly List<HttpClient> clients = []; public int Count => clients.Count; }
    public sealed class FromGenericArgument { public Dictionary<string, List<HttpClient>>? Map { get; set; } }
    public sealed class FromMethodParameter { public void Send(HttpMessageHandler handler) { _ = handler; } }
    public sealed class FromLocalAndCall { public int Run() { var uri = new Uri("http://localhost"); using var c = new HttpClient(); return uri.Port + (c.Timeout == TimeSpan.Zero ? 1 : 0); } }
    public sealed class FromStaticCall { public object Run() => HttpMethod.Get; }
    public sealed class FromLambda { public Func<object> Make() => () => new HttpClient(); }
    public sealed class FromAsync { public async Task<int> Run() { await Task.Delay(1); using var c = new HttpClient(); return c.MaxResponseContentBufferSize > 0 ? 1 : 0; } }
    public sealed class FromCatch { public void Run() { try { GC.KeepAlive(this); } catch (HttpRequestException) { } } }
    public sealed class FromEvent { public event EventHandler<HttpRequestMessage>? Raised; public void Raise() => Raised?.Invoke(this, null!); }
    public sealed class FromNested { public sealed class Inner { public HttpClient? Client; } }
    public sealed class FromGenericConstraint { public void Run<T>() where T : HttpClient { } }
    public interface IOnlyPrimitives { bool IsDeleted { get; set; } }
public sealed class Clean { public int Run() => new List<string>().Count; }
#pragma warning restore CA1822, CA1051, CA1812, CA1852, CA1815, CA1716, CA1034, CA1003, CA1711, CA1050, CS0067, CA1062, CA2000, CA1307, CA2201

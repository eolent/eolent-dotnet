using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Eolent.Kernel.Http;

/// <summary>Settings of the check of outgoing addresses (configuration section <c>Eolent:OutgoingAddresses</c>).</summary>
public sealed class OutgoingAddressOptions
{
    /// <summary>
    /// Targets that are allowed although they resolve to a private or loopback address, as <c>host:port</c> (for example the conformance suite's webhook receiver,
    /// <c>localhost:8090</c>). For tests and development only: a Production host refuses to start with an exemption (spec/events.md section 9).
    /// </summary>
    public IList<string> Exempt { get; } = [];

    /// <summary>Whether <c>http</c> targets are allowed. Default: only in Development; elsewhere a target must use <c>https</c>.</summary>
    public bool? AllowHttp { get; set; }
}

/// <summary>Resolves a host name to its addresses; replaceable in tests.</summary>
public interface IHostAddressResolver
{
    /// <summary>The addresses of <paramref name="host"/>.</summary>
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken);
}

/// <summary>The resolver of the operating system.</summary>
public sealed class DnsHostAddressResolver : IHostAddressResolver
{
    /// <inheritdoc />
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
        => IPAddress.TryParse(host, out var literal) ? Task.FromResult(new[] { literal }) : Dns.GetHostAddressesAsync(host, cancellationToken);
}

/// <summary>The outcome of checking a target address.</summary>
/// <param name="Allowed">Whether a request may go there.</param>
/// <param name="Reason">Why not, in words for a log or a validation message (never a resolved address of an internal network).</param>
/// <param name="Addresses">The addresses that passed, the ones a connection may use.</param>
public sealed record OutgoingAddressCheck(bool Allowed, string? Reason, IReadOnlyList<IPAddress> Addresses)
{
    internal static OutgoingAddressCheck Refuse(string reason) => new(false, reason, []);
}

/// <summary>A request was refused because its target address is not allowed (ADR 0021 decision 5). The message says why and holds no resolved internal address.</summary>
public sealed class OutgoingAddressRefusedException : HttpRequestException
{
    /// <summary>Creates the exception.</summary>
    public OutgoingAddressRefusedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    public OutgoingAddressRefusedException()
        : base("The target address of the request is not allowed.")
    {
    }

    /// <summary>Creates the exception.</summary>
    public OutgoingAddressRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The check of an outgoing address that a tenant or an operator can set (ADR 0021 decision 5, spec/events.md section 9): the host is resolved and refused when any of its addresses is private,
/// loopback, link-local, unspecified, shared (100.64.0.0/10) or multicast, IPv4 and IPv6, IPv4-mapped IPv6 included; <c>https</c> is required outside Development. <see cref="ConnectAsync"/> is the
/// <c>ConnectCallback</c> of a <see cref="SocketsHttpHandler"/>: it checks again at connection time and connects to the address that passed, so a name that resolves differently the second time (DNS
/// rebinding) cannot reach an internal address. Redirects are not followed by the clients that use it.
/// </summary>
public sealed class OutgoingAddressGuard
{
    private readonly IHostAddressResolver _resolver;
    private readonly HashSet<string> _exempt;
    private readonly bool _allowHttp;

    /// <summary>Creates the guard.</summary>
    public OutgoingAddressGuard(IOptions<OutgoingAddressOptions> options, IHostEnvironment environment, IHostAddressResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(resolver);
        _resolver = resolver;
        _exempt = new HashSet<string>(options.Value.Exempt.Select(static e => e.Trim().ToLowerInvariant()), StringComparer.Ordinal);
        _allowHttp = options.Value.AllowHttp ?? environment.IsDevelopment();
    }

    /// <summary>Checks <paramref name="target"/> before it is stored or called: an absolute <c>http</c> or <c>https</c> address whose host resolves only to public addresses.</summary>
    public async Task<OutgoingAddressCheck> CheckAsync(Uri target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!target.IsAbsoluteUri || (target.Scheme != Uri.UriSchemeHttps && target.Scheme != Uri.UriSchemeHttp))
        {
            return OutgoingAddressCheck.Refuse("The address must be an absolute http or https address.");
        }

        if (!string.IsNullOrEmpty(target.UserInfo))
        {
            return OutgoingAddressCheck.Refuse("The address must not hold a user name or password.");
        }

        if (target.Scheme == Uri.UriSchemeHttp && !_allowHttp && !IsExempt(target.IdnHost, target.Port))
        {
            return OutgoingAddressCheck.Refuse("The address must use https.");
        }

        return await ResolveAsync(target.IdnHost, target.Port, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The <c>ConnectCallback</c> of a <see cref="SocketsHttpHandler"/>: resolves and checks the host, then connects to the first address that passed.</summary>
    /// <exception cref="OutgoingAddressRefusedException">The address is not allowed.</exception>
    public async ValueTask<System.IO.Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var check = await ResolveAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
        if (!check.Allowed)
        {
            throw new OutgoingAddressRefusedException(check.Reason!);
        }

        // Each address that passed, in the resolver's order, until one connects: a host whose first address is unreachable (IPv6 on a network without it) still works, and no other address is used.
        SocketException? last = null;
        foreach (var address in check.Addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(address, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException exception)
            {
                socket.Dispose();
                last = exception;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw last!;
    }

    /// <summary>Whether <paramref name="address"/> is one that an outgoing request must never reach.</summary>
    public static bool IsInternal(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 0 // "this network", 0.0.0.0 included
                || b[0] == 10
                || b[0] == 127
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127) // shared address space
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 192 && b[1] == 0 && b[2] == 0) // IETF protocol assignments
                || b[0] >= 224; // multicast, reserved, broadcast
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Loopback) || address.Equals(IPAddress.IPv6None) || address.Equals(IPAddress.IPv6Any))
            {
                return true;
            }

            var b = address.GetAddressBytes();

            // Translation prefixes carry an IPv4 address that a gateway reaches: NAT64 64:ff9b::/96 (RFC 6052) and its local-use 64:ff9b:1::/48, and 6to4 2002::/16. The embedded address is checked.
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b)
            {
                return IsInternal(new IPAddress(b[12..16])) || (b[4] == 0x00 && b[5] == 0x01);
            }

            if (b[0] == 0x20 && b[1] == 0x02)
            {
                return IsInternal(new IPAddress(b[2..6]));
            }

            return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast
                || (b[0] & 0xfe) == 0xfc // unique local fc00::/7
                || (b.Take(10).All(static x => x == 0) && b[10] == 0 && b[11] == 0); // IPv4-compatible ::a.b.c.d
        }

        return true;
    }

    private bool IsExempt(string host, int port) => _exempt.Contains($"{host.ToLowerInvariant()}:{port}");

    private async Task<OutgoingAddressCheck> ResolveAsync(string host, int port, CancellationToken cancellationToken)
    {
        IPAddress[] addresses;
        try
        {
            addresses = await _resolver.ResolveAsync(host.Trim('[', ']'), cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            return OutgoingAddressCheck.Refuse("The host name of the address cannot be resolved.");
        }

        if (addresses.Length == 0)
        {
            return OutgoingAddressCheck.Refuse("The host name of the address cannot be resolved.");
        }

        if (IsExempt(host, port))
        {
            return new OutgoingAddressCheck(true, null, addresses);
        }

        return addresses.Any(IsInternal)
            ? OutgoingAddressCheck.Refuse("The address resolves to a private, loopback, link-local or otherwise internal address.")
            : new OutgoingAddressCheck(true, null, addresses);
    }
}

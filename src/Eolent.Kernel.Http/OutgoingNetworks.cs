using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;

namespace Eolent.Kernel.Http;

/// <summary>The lists of private networks that clients may reach (hub ADR 0025): parsing and the rules an entry must keep.</summary>
internal static class OutgoingNetworks
{
    // The delivery client of the webhooks module: its targets are tenant data, so it never gets a list (spec/events.md section 9). Only this name is known here: another client with targets that
    // a tenant sets is not recognised, so whoever registers one must not give it a list (docs/integrations.md). Keep the name in step with the module.
    private const string WebhookDelivery = "Webhooks.Delivery";

    // Refused whatever a list says.
    private static readonly IPNetwork[] Floor =
    [
        IPNetwork.Parse("0.0.0.0/8"), IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("169.254.0.0/16"), IPNetwork.Parse("224.0.0.0/4"),
        IPNetwork.Parse("::/128"), IPNetwork.Parse("::1/128"), IPNetwork.Parse("fe80::/10"), IPNetwork.Parse("ff00::/8"),
    ];

    // Cloud metadata addresses, refused whatever a list says although some lie inside a private class (hub ADR 0025). An entry that covers one is accepted; the address itself is never allowed.
    private static readonly IPNetwork[] Metadata =
    [
        IPNetwork.Parse("169.254.169.254/32"), IPNetwork.Parse("fd00:ec2::254/128"), IPNetwork.Parse("100.100.100.200/32"), IPNetwork.Parse("192.0.0.192/32"),
    ];

    // The only classes a list may name addresses of.
    private static readonly IPNetwork[] Private =
    [
        IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16"), IPNetwork.Parse("100.64.0.0/10"), IPNetwork.Parse("fc00::/7"),
    ];

    public static bool IsFloor(IPAddress address)
    {
        var judged = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return Floor.Any(network => network.Contains(judged)) || Metadata.Any(network => network.Contains(judged));
    }

    /// <summary>The networks of every client that has a list, by client name.</summary>
    /// <exception cref="InvalidOperationException">An entry is not allowed; the message names it.</exception>
    public static IReadOnlyDictionary<string, IReadOnlyList<IPNetwork>> Parse(OutgoingAddressOptions options)
    {
        var lists = new Dictionary<string, IReadOnlyList<IPNetwork>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (client, settings) in options.Clients)
        {
            if (settings.AllowedNetworks.Count == 0)
            {
                continue;
            }

            if (string.Equals(client, WebhookDelivery, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"The client \"{client}\" cannot have AllowedNetworks: webhook subscribers are tenant data and keep the strict check of addresses.");
            }

            lists[client] = settings.AllowedNetworks.Select(entry => ParseEntry(client, entry)).Distinct().ToArray();
        }

        return lists;
    }

    private static IPNetwork ParseEntry(string client, string entry)
    {
        InvalidOperationException Refuse(string why) => new($"AllowedNetworks of the client \"{client}\" has the entry \"{entry}\", which {why}.");

        var parts = (entry ?? string.Empty).Trim().Split('/');
        if (parts.Length != 2
            || parts[0].Contains('%', StringComparison.Ordinal)
            || !IPAddress.TryParse(parts[0], out var address)
            // An IPv4 network is written as IPv4: a mapped one would be compared as IPv4 with the prefix of IPv6.
            || address.IsIPv4MappedToIPv6
            // IPAddress reads shorthand and octal IPv4 forms ("10.1", "010.0.0.0"); only the plain dotted form is an entry.
            || (address.AddressFamily == AddressFamily.InterNetwork && address.ToString() != parts[0])
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix)
            || prefix > address.GetAddressBytes().Length * 8)
        {
            throw Refuse("is not a CIDR range such as 10.20.0.0/16 or fd00:1234::/48");
        }

        if (!IsNetworkAddress(address, prefix))
        {
            throw Refuse("has bits set after its prefix, so it is not the address of a network");
        }

        var network = new IPNetwork(address, prefix);
        if (Floor.Any(floor => floor.Contains(network.BaseAddress) || network.Contains(floor.BaseAddress)))
        {
            throw Refuse("overlaps loopback, link-local, unspecified or multicast addresses, which are always refused");
        }

        if (!Private.Any(range => network.PrefixLength >= range.PrefixLength && range.Contains(network.BaseAddress)))
        {
            throw Refuse("is not wholly inside a private class (10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16, 100.64.0.0/10, fc00::/7)");
        }

        return network;
    }

    private static bool IsNetworkAddress(IPAddress address, int prefix)
    {
        var bytes = address.GetAddressBytes();
        for (var bit = prefix; bit < bytes.Length * 8; bit++)
        {
            if ((bytes[bit / 8] & (0x80 >> (bit % 8))) != 0)
            {
                return false;
            }
        }

        return true;
    }
}

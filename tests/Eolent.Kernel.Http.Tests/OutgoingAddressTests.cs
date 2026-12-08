using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Eolent.Kernel.Http.Tests;

/// <summary>The check of outgoing addresses a tenant or an operator can set (ADR 0021 decision 5, spec/events.md section 9).</summary>
public sealed class OutgoingAddressTests
{
    private sealed class FixedResolver(Dictionary<string, IPAddress[]> names) : IHostAddressResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
            => IPAddress.TryParse(host, out var literal) ? Task.FromResult(new[] { literal })
                : names.TryGetValue(host, out var addresses) ? Task.FromResult(addresses)
                : throw new SocketException((int)SocketError.HostNotFound);
    }

    private static OutgoingAddressGuard Guard(string environment = "Production", params string[] exempt)
    {
        var options = new OutgoingAddressOptions();
        foreach (var e in exempt)
        {
            options.Exempt.Add(e);
        }

        return new OutgoingAddressGuard(
            Options.Create(options),
            new EolentHttpClientTests.Environment(environment),
            new FixedResolver(new()
            {
                ["public.example.com"] = [IPAddress.Parse("93.184.215.14")],
                ["sneaky.example.com"] = [IPAddress.Parse("93.184.215.14"), IPAddress.Parse("10.1.2.3")],
                ["metadata.example.com"] = [IPAddress.Parse("169.254.169.254")],
                ["mapped.example.com"] = [IPAddress.Parse("::ffff:127.0.0.1")],
            }));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("172.16.5.4", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.1.1", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("224.0.0.1", true)]
    [InlineData("255.255.255.255", true)]
    [InlineData("93.184.215.14", false)]
    [InlineData("::1", true)]
    [InlineData("::", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd00::1", true)]
    [InlineData("ff02::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:10.0.0.1", true)]
    [InlineData("::ffff:93.184.215.14", false)]
    [InlineData("2606:2800:21f:cb07:6820:80da:af6b:8b2c", false)]
    [InlineData("64:ff9b::a9fe:a9fe", true)]
    [InlineData("64:ff9b::a00:1", true)]
    [InlineData("64:ff9b::5db8:d70e", false)]
    [InlineData("2002:a00:1::1", true)]
    [InlineData("2002:5db8:d70e::1", false)]
    public void Internal_addresses_are_recognised_in_both_families(string address, bool isInternal)
        => Assert.Equal(isInternal, OutgoingAddressGuard.IsInternal(IPAddress.Parse(address)));

    [Theory]
    [InlineData("https://public.example.com/hooks", true)]
    [InlineData("https://sneaky.example.com/hooks", false)]
    [InlineData("https://metadata.example.com/latest", false)]
    [InlineData("http://169.254.169.254/latest/meta-data", false)]
    [InlineData("https://mapped.example.com/", false)]
    [InlineData("https://[::1]/", false)]
    [InlineData("http://public.example.com/hooks", false)]
    [InlineData("https://unknown.example.com/", false)]
    [InlineData("https://user:pass@public.example.com/", false)]
    [InlineData("ftp://public.example.com/", false)]
    public async Task A_target_is_allowed_only_when_every_address_is_public_and_it_uses_https(string target, bool allowed)
    {
        var check = await Guard().CheckAsync(new Uri(target), CancellationToken.None);

        Assert.Equal(allowed, check.Allowed);
        Assert.DoesNotContain("10.1.2.3", check.Reason ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Development_allows_http_and_an_exempted_host_and_port_passes()
    {
        Assert.True((await Guard("Development").CheckAsync(new Uri("http://public.example.com/"), CancellationToken.None)).Allowed);
        var exempt = Guard("Testing", "127.0.0.1:8090");
        Assert.True((await exempt.CheckAsync(new Uri("http://127.0.0.1:8090/hooks"), CancellationToken.None)).Allowed);
        Assert.False((await exempt.CheckAsync(new Uri("http://127.0.0.1:8091/hooks"), CancellationToken.None)).Allowed);
    }

    // A real listener on loopback: the client with CheckAddresses never connects to it unless it is exempted, and a redirect it answers is not followed.
    [Fact]
    public async Task A_checked_client_refuses_loopback_connects_to_an_exempted_one_and_does_not_follow_redirects()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepted = 0;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var socket = await listener.AcceptSocketAsync();
                Interlocked.Increment(ref accepted);
                var buffer = new byte[4096];
                await socket.ReceiveAsync(buffer, SocketFlags.None);
                await socket.SendAsync(Encoding.ASCII.GetBytes("HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:1/elsewhere\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), SocketFlags.None);
            }
        });

        static ServiceProvider Client(string exempt)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IHostEnvironment>(new EolentHttpClientTests.Environment("Testing"));
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(exempt.Length == 0 ? [] : new Dictionary<string, string?> { ["Eolent:OutgoingAddresses:Exempt:0"] = exempt, ["Eolent:OutgoingAddresses:AllowHttp"] = "true" }).Build();
            services.AddEolentOutgoingAddresses(configuration);
            services.AddEolentHttpClient<EolentHttpClientTests.IRates, EolentHttpClientTests.Rates>("Partner.Hooks", static o =>
            {
                o.CheckAddresses = true;
                o.MaxRetries = 0;
            });
            return services.BuildServiceProvider();
        }

        await using (var refused = Client(string.Empty))
        {
            await Assert.ThrowsAsync<OutgoingAddressRefusedException>(() => refused.GetRequiredService<EolentHttpClientTests.IRates>().Http.GetAsync(new Uri($"http://127.0.0.1:{port}/hooks")));
        }

        Assert.Equal(0, Volatile.Read(ref accepted));

        await using var allowed = Client($"127.0.0.1:{port}");
        using var response = await allowed.GetRequiredService<EolentHttpClientTests.IRates>().Http.GetAsync(new Uri($"http://127.0.0.1:{port}/hooks"));
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal(1, Volatile.Read(ref accepted));
    }

    [Fact]
    public async Task The_hosts_configuration_is_read_when_none_is_given_so_an_exemption_is_never_missed()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Eolent:OutgoingAddresses:Exempt:0"] = "localhost:8090" }).Build());
        services.AddSingleton<IHostEnvironment>(new EolentHttpClientTests.Environment(Environments.Production));
        services.AddEolentOutgoingAddresses();
        await using var provider = services.BuildServiceProvider();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Assert.Single(provider.GetServices<IHostedService>()).StartAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_production_host_with_an_exempted_address_does_not_start()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new EolentHttpClientTests.Environment(Environments.Production));
        services.AddEolentOutgoingAddresses(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Eolent:OutgoingAddresses:Exempt:0"] = "localhost:8090" }).Build());
        await using var provider = services.BuildServiceProvider();
        var check = Assert.Single(provider.GetServices<IHostedService>());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => check.StartAsync(CancellationToken.None));

        Assert.Contains("Exempt", error.Message, StringComparison.Ordinal);
    }
}

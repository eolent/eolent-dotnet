using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Outgoing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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

    // Answers in turn, and repeats the last answer: a name that resolves differently the second time (DNS rebinding).
    private sealed class ChangingResolver(params IPAddress[][] answers) : IHostAddressResolver
    {
        private int _calls;

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
            => Task.FromResult(answers[Math.Min(Interlocked.Increment(ref _calls), answers.Length) - 1]);
    }

    private static IPAddress[] Addresses(params string[] addresses) => [.. addresses.Select(IPAddress.Parse)];

    private static OutgoingAddressGuard Listed(string[] answer, params string[] networks)
    {
        var options = new OutgoingAddressOptions();
        var client = new OutgoingClientAddressOptions();
        foreach (var network in networks)
        {
            client.AllowedNetworks.Add(network);
        }

        options.Clients["Partner.Hooks"] = client;
        return new OutgoingAddressGuard(Options.Create(options), new EolentHttpClientTests.Environment("Production"), new ChangingResolver(Addresses(answer)))
            .ForClient("Partner.Hooks");
    }

    private static ServiceProvider ListedHost(Dictionary<string, string?> configuration, Action<EolentHttpClientOptions>? configure = null, IHostAddressResolver? resolver = null,
        ILoggerProvider? logs = null, string name = "Partner.Hooks")
    {
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            if (logs is not null)
            {
                logging.AddProvider(logs);
            }
        });
        services.AddSingleton<IHostEnvironment>(new EolentHttpClientTests.Environment(Environments.Production));
        if (resolver is not null)
        {
            services.AddSingleton(resolver);
        }

        services.AddEolentOutgoingAddresses(new ConfigurationBuilder().AddInMemoryCollection(configuration).Build());
        services.AddEolentHttpClient<EolentHttpClientTests.IRates, EolentHttpClientTests.Rates>(name, o =>
        {
            o.CheckAddresses = true;
            o.MaxRetries = 0;
            configure?.Invoke(o);
        });
        return services.BuildServiceProvider();
    }

    private static Dictionary<string, string?> Networks(string client, params string[] networks)
        => networks.Select((network, i) => ($"Eolent:OutgoingAddresses:Clients:{client}:AllowedNetworks:{i}", network))
            .ToDictionary(static p => p.Item1, static p => (string?)p.network);

    private static Task Start(ServiceProvider provider) => Assert.Single(provider.GetServices<IHostedService>()).StartAsync(CancellationToken.None);

    [Theory]
    [InlineData("10.20.0.5", true)]
    [InlineData("::ffff:10.20.0.5", true)]
    [InlineData("fd00:1234::7", true)]
    [InlineData("100.100.1.1", true)]
    [InlineData("93.184.215.14", true)]
    [InlineData("10.21.0.5", false)]
    [InlineData("::ffff:10.21.0.5", false)]
    [InlineData("fd00:9999::7", false)]
    [InlineData("64:ff9b::a14:5", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("::ffff:169.254.169.254", false)]
    [InlineData("fe80::1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("ff02::1", false)]
    public async Task A_list_allows_its_private_networks_and_nothing_below_the_floor(string address, bool allowed)
    {
        var guard = Listed([address], "10.20.0.0/16", "fd00:1234::/48", "100.64.0.0/10");

        var check = await guard.CheckAsync(new Uri("https://git.example.test/"), CancellationToken.None);

        Assert.Equal(allowed, check.Allowed);
        Assert.DoesNotContain(address, check.Reason ?? string.Empty, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("fd00:ec2::254")]
    [InlineData("100.100.100.200")]
    [InlineData("::ffff:100.100.100.200")]
    [InlineData("192.0.0.192")]
    public async Task A_metadata_address_is_refused_although_a_whole_class_is_listed(string address)
    {
        var guard = Listed([address], "fc00::/7", "100.64.0.0/10", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16");

        var check = await guard.CheckAsync(new Uri("https://git.example.test/"), CancellationToken.None);

        Assert.False(check.Allowed);
        Assert.Contains("whatever AllowedNetworks says", check.Reason!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://[fd00:ec2::254]/latest/meta-data")]
    [InlineData("https://100.100.100.200/latest/meta-data")]
    [InlineData("https://192.0.0.192/opc/v1/instance")]
    public async Task A_client_with_whole_classes_listed_refuses_a_request_to_a_metadata_address(string target)
    {
        await using var provider = ListedHost(Networks("Partner.Hooks", "fc00::/7", "100.64.0.0/10"));
        await Start(provider);

        var error = await Assert.ThrowsAsync<OutgoingAddressRefusedException>(
            () => provider.GetRequiredService<EolentHttpClientTests.IRates>().Http.GetAsync(new Uri(target)));

        Assert.Contains("whatever AllowedNetworks says", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_list_a_private_address_stays_refused()
    {
        var guard = Listed(["::ffff:10.20.0.5"]);

        Assert.False((await guard.CheckAsync(new Uri("https://git.example.test/"), CancellationToken.None)).Allowed);
    }

    [Fact]
    public async Task A_refusal_names_the_client_and_a_list_does_not_allow_http()
    {
        var outside = await Listed(["10.30.0.1"], "10.20.0.0/16").CheckAsync(new Uri("https://git.example.test/"), CancellationToken.None);
        var http = await Listed(["10.20.0.5"], "10.20.0.0/16").CheckAsync(new Uri("http://git.example.test/"), CancellationToken.None);

        Assert.Contains("Partner.Hooks", outside.Reason!, StringComparison.Ordinal);
        Assert.False(http.Allowed);
    }

    [Theory]
    [InlineData(new[] { "10.20.0.5", "93.184.215.14" }, "10.20.0.5")]
    [InlineData(new[] { "93.184.215.14", "10.20.0.5" }, "93.184.215.14")]
    [InlineData(new[] { "10.20.0.5", "10.20.0.6" }, "10.20.0.5")]
    [InlineData(new[] { "10.20.0.5", "10.30.0.1" }, null)]
    [InlineData(new[] { "93.184.215.14", "10.30.0.1" }, null)]
    [InlineData(new[] { "10.20.0.5", "127.0.0.1" }, null)]
    [InlineData(new[] { "93.184.215.14", "169.254.169.254" }, null)]
    public async Task An_answer_with_several_addresses_passes_only_as_a_whole_and_is_pinned_to_the_first(string[] answer, string? pinned)
    {
        var check = await Listed(answer, "10.20.0.0/16").CheckAsync(new Uri("https://git.example.test/"), CancellationToken.None);

        Assert.Equal(pinned is not null, check.Allowed);
        Assert.Equal(pinned is null ? [] : Addresses(pinned), check.Addresses);
    }

    [Theory]
    [InlineData("169.254.0.0/16")]
    [InlineData("127.0.0.0/8")]
    [InlineData("0.0.0.0/0")]
    [InlineData("::/0")]
    [InlineData("fe80::/10")]
    [InlineData("8.8.8.0/24")]
    [InlineData("1.20.0.0/16")]
    [InlineData("10.0.0.0/7")]
    [InlineData("172.0.0.0/8")]
    [InlineData("::ffff:10.20.0.0/112")]
    [InlineData("fd00::/6")]
    [InlineData("10.20.0.5/16")]
    [InlineData("10.20.0.0")]
    [InlineData("10.20/16")]
    [InlineData("010.0.0.0/8")]
    [InlineData("10.0.0.0/33")]
    [InlineData("intranet")]
    [InlineData("")]
    public async Task A_host_with_an_entry_that_is_not_allowed_does_not_start(string entry)
    {
        await using var provider = ListedHost(Networks("Partner.Hooks", "10.20.0.0/16", entry));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Start(provider));

        Assert.Contains($"\"{entry}\"", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_list_in_code_is_checked_like_one_in_configuration()
    {
        await using var bad = ListedHost([], static o => o.AllowedNetworks.Add("169.254.0.0/16"));
        await using var good = ListedHost([], static o => o.AllowedNetworks.Add("10.20.0.0/16"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Start(bad));
        await Start(good);
        var guard = good.GetRequiredService<OutgoingAddressGuard>().ForClient("Partner.Hooks");
        Assert.True((await guard.CheckAsync(new Uri("https://10.20.0.5/"), CancellationToken.None)).Allowed);
    }

    [Fact]
    public async Task A_list_for_an_unknown_client_an_unchecked_one_or_the_webhook_deliveries_stops_the_host()
    {
        await using var unknown = ListedHost(Networks("Partner.Hoks", "10.20.0.0/16"));
        await using var unchecked_ = ListedHost(Networks("Partner.Hooks", "10.20.0.0/16"), static o => o.CheckAddresses = false);
        await using var webhooks = ListedHost(Networks("webhooks.delivery", "10.20.0.0/16"), name: "Webhooks.Delivery");

        Assert.Contains("Partner.Hoks", (await Assert.ThrowsAsync<InvalidOperationException>(() => Start(unknown))).Message, StringComparison.Ordinal);
        Assert.Contains("CheckAddresses", (await Assert.ThrowsAsync<InvalidOperationException>(() => Start(unchecked_))).Message, StringComparison.Ordinal);
        Assert.Contains("tenant data", (await Assert.ThrowsAsync<InvalidOperationException>(() => Start(webhooks))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_list_is_one_clients_only_and_is_logged_once_as_a_warning()
    {
        var logs = new ListLoggerProvider();
        // The same network twice in configuration and once more in code: it is listed once.
        await using var provider = ListedHost(Networks("Partner.Hooks", "10.20.0.0/16", "10.20.0.0/16"), static o => o.AllowedNetworks.Add("10.20.0.0/16"), logs: logs);

        await Start(provider);

        var warning = Assert.Single(logs.Warnings);
        Assert.Equal("Outgoing client Partner.Hooks may reach the private networks 10.20.0.0/16", warning);
        var guard = provider.GetRequiredService<OutgoingAddressGuard>();
        var target = new Uri("https://10.20.0.5/");
        Assert.True((await guard.ForClient("Partner.Hooks").CheckAsync(target, CancellationToken.None)).Allowed);
        Assert.False((await guard.ForClient("Other.Client").CheckAsync(target, CancellationToken.None)).Allowed);
        Assert.False((await guard.CheckAsync(target, CancellationToken.None)).Allowed);
    }

    [Theory]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://[::ffff:169.254.169.254]/latest/meta-data")]
    public async Task A_listed_client_refuses_the_metadata_address(string target)
    {
        await using var provider = ListedHost(Networks("Partner.Hooks", "10.20.0.0/16"));

        var error = await Assert.ThrowsAsync<OutgoingAddressRefusedException>(
            () => provider.GetRequiredService<EolentHttpClientTests.IRates>().Http.GetAsync(new Uri(target)));

        Assert.Contains("whatever AllowedNetworks says", error.Message, StringComparison.Ordinal);
    }

    // The first answer passes the check before the request; the answer at connection time decides what is connected to.
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.30.0.1")]
    public async Task A_name_that_changes_its_answer_cannot_reach_a_refused_address(string second)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await using var provider = ListedHost(Networks("Partner.Hooks", "10.20.0.0/16"), resolver: new ChangingResolver(Addresses("10.20.0.5"), Addresses(second)));

        // Refused at connection time, inside the connection's own exception: the caller gets the refusal itself, with that exception inside it.
        var error = await Assert.ThrowsAsync<OutgoingAddressRefusedException>(
            () => provider.GetRequiredService<EolentHttpClientTests.IRates>().Http.GetAsync(new Uri($"https://rebind.example.test:{port}/")));

        Assert.Equal(OutgoingCallFailureKind.NotConfigured, error.Kind);
        Assert.IsType<OutgoingAddressRefusedException>(Assert.IsAssignableFrom<HttpRequestException>(error.InnerException).InnerException);
        Assert.False(listener.Pending());
    }

    private sealed class ListLoggerProvider : ILoggerProvider, ILogger
    {
        public List<string> Warnings { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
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

    // A proxy for one port only, so that tests running at the same time are not sent through it.
    private sealed class PortProxy(int port) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }

        public Uri? GetProxy(Uri destination) => destination.Port == port ? new Uri("http://127.0.0.1:1/") : null;

        public bool IsBypassed(Uri host) => host.Port != port;
    }

    [Fact]
    public async Task A_checked_client_connects_directly_although_a_proxy_is_configured_and_says_so_once()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var socket = await listener.AcceptSocketAsync();
                await socket.ReceiveAsync(new byte[4096], SocketFlags.None);
                await socket.SendAsync(Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"), SocketFlags.None);
            }
        });
        var logs = new ListLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(logs));
        services.AddSingleton<IHostEnvironment>(new EolentHttpClientTests.Environment("Testing"));
        services.AddEolentOutgoingAddresses(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Eolent:OutgoingAddresses:Exempt:0"] = $"127.0.0.1:{port}",
            ["Eolent:OutgoingAddresses:AllowHttp"] = "true",
        }).Build());
        services.AddEolentHttpClient<EolentHttpClientTests.IRates, EolentHttpClientTests.Rates>("Partner.Hooks", static o =>
        {
            o.CheckAddresses = true;
            o.MaxRetries = 0;
        });

        var before = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new PortProxy(port);
        try
        {
            await using var provider = services.BuildServiceProvider();
            var http = provider.GetRequiredService<EolentHttpClientTests.IRates>().Http;
            for (var call = 0; call < 2; call++)
            {
                using var response = await http.GetAsync(new Uri($"http://127.0.0.1:{port}/hooks"));
                Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            }
        }
        finally
        {
            HttpClient.DefaultProxy = before;
        }

        Assert.Contains("does not use the configured HTTP proxy", Assert.Single(logs.Warnings), StringComparison.Ordinal);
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

using System.Collections.Generic;
using Eolent.Kernel.Http;
using Eolent.Mail.Api;
using Eolent.Mail.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Eolent.Mail.Tests;

public sealed class MailDevelopmentRelayTests
{
    private sealed class Environment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "tests";

        public string ContentRootPath { get; set; } = System.AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static ServiceProvider Build(string environment, Dictionary<string, string?> values)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        services.AddSingleton<IHostEnvironment>(new Environment(environment));
        new MailModule().ConfigureServices(services);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void In_Development_the_configured_catcher_is_the_relay_and_the_only_exempted_address()
    {
        using var provider = Build("Development", new() { ["Mail:DevRelay:Host"] = "localhost", ["Mail:DevRelay:Port"] = "2525" });

        var relay = provider.GetRequiredService<MailDevelopmentRelay>();
        Assert.True(relay.IsOn);
        Assert.Equal("localhost", relay.Host);
        Assert.Equal(2525, relay.Port);
        Assert.Equal("noreply@example.test", relay.SenderAddress);
        Assert.Equal(["localhost:2525"], provider.GetRequiredService<IOptions<OutgoingAddressOptions>>().Value.Exempt);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void Outside_Development_the_section_is_never_read_and_nothing_is_exempted(string environment)
    {
        using var provider = Build(environment, new() { ["Mail:DevRelay:Host"] = "localhost", ["Mail:DevRelay:Port"] = "2525" });

        Assert.False(provider.GetRequiredService<MailDevelopmentRelay>().IsOn);
        Assert.Empty(provider.GetRequiredService<IOptions<OutgoingAddressOptions>>().Value.Exempt);
    }

    [Theory]
    [InlineData("", "2525")]
    [InlineData("localhost", "")]
    [InlineData("localhost", "0")]
    [InlineData("localhost", "70000")]
    [InlineData("localhost", "abc")]
    public void An_incomplete_or_invalid_section_means_no_development_relay(string host, string port)
    {
        using var provider = Build("Development", new() { ["Mail:DevRelay:Host"] = host, ["Mail:DevRelay:Port"] = port });

        Assert.False(provider.GetRequiredService<MailDevelopmentRelay>().IsOn);
        Assert.Empty(provider.GetRequiredService<IOptions<OutgoingAddressOptions>>().Value.Exempt);
    }
}

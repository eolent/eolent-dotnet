using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Eolent.Kernel.Settings;
using Eolent.Mail.Application;
using Eolent.Mail.Domain;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.Mail.Tests;

public sealed class MailTests
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000a1");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-0000000000b1");

    private sealed class FakeSettings(Dictionary<string, string> global, Dictionary<(Guid, string), string>? tenant = null) : ISettings
    {
        public Task<T> GetAsync<T>(string name, SettingContext? context = null, System.Threading.CancellationToken cancellationToken = default)
        {
            if (context?.TenantId is { } id && tenant is not null && tenant.TryGetValue((id, name), out var own))
            {
                return Task.FromResult((T)(object)own);
            }

            var value = global.TryGetValue(name, out var found) ? found : string.Empty;
            return Task.FromResult(typeof(T) == typeof(int) ? (T)(object)(name == MailSettings.Port ? 587 : 0) : (T)(object)value);
        }

        public Task<string?> GetStringAtLevelAsync(string name, SettingLevel level, SettingContext? context = null, System.Threading.CancellationToken cancellationToken = default)
            => Task.FromResult(global.TryGetValue(name, out var found) ? found : null);

        public Task<T?> GetAtLevelAsync<T>(string name, SettingLevel level, SettingContext? context = null, System.Threading.CancellationToken cancellationToken = default)
            where T : struct => throw new NotSupportedException();

        public Task SetAsync(string name, SettingLevel level, object value, SettingContext? context = null, System.Threading.CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task RemoveAsync(string name, SettingLevel level, SettingContext? context = null, System.Threading.CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<SettingState> GetStateAsync(string name, SettingLevel level, SettingContext? context = null, System.Threading.CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Environment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static MailSettingsResolver Resolver(Dictionary<string, string> global, Dictionary<(Guid, string), string>? tenant = null, string environment = "Production", MailDevelopmentRelay? relay = null)
        => new(new FakeSettings(global, tenant), new Environment(environment), NullLogger<MailSettingsResolver>.Instance, relay);

    private static readonly MailDevelopmentRelay Catcher = new("localhost", 2525, MailDevelopmentRelay.DefaultSenderAddress);

    private static Dictionary<string, string> Configured() => new()
    {
        [MailSettings.Host] = "smtp.example.com",
        [MailSettings.Security] = "starttls",
        [MailSettings.SenderAddress] = "noreply@example.com",
    };

    [Fact]
    public void The_message_id_is_the_same_for_the_same_tenant_and_key_and_differs_across_tenants_and_hides_the_key()
    {
        var one = MessageIds.For(TenantA, "order-17:confirmation", "noreply@example.com");

        Assert.Equal(one, MessageIds.For(TenantA, "order-17:confirmation", "noreply@example.com"));
        Assert.NotEqual(one, MessageIds.For(TenantB, "order-17:confirmation", "noreply@example.com"));
        Assert.NotEqual(one, MessageIds.For(Guid.Empty, "order-17:confirmation", "noreply@example.com"));
        Assert.EndsWith("@example.com", one, StringComparison.Ordinal);
        Assert.DoesNotContain("order", one, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_host_or_a_sender_mail_is_not_configured()
    {
        Assert.Equal(MailFailure.NotConfigured, (await Resolver([]).ResolveAsync(TenantA, default)).Failure);
        var noSender = Configured();
        noSender.Remove(MailSettings.SenderAddress);
        Assert.Equal(MailFailure.NotConfigured, (await Resolver(noSender).ResolveAsync(TenantA, default)).Failure);
    }

    [Fact]
    public async Task Security_none_is_refused_outside_development_and_allowed_in_it()
    {
        var settings = Configured();
        settings[MailSettings.Security] = "none";

        Assert.Equal(MailFailure.TlsRequired, (await Resolver(settings).ResolveAsync(TenantA, default)).Failure);
        var development = (await Resolver(settings, environment: "Development").ResolveAsync(TenantA, default)).Mail;
        Assert.False(development!.Smtp.StartTls);
        settings[MailSettings.Security] = "ssl";
        Assert.Equal(MailFailure.TlsRequired, (await Resolver(settings, environment: "Development").ResolveAsync(TenantA, default)).Failure);
    }

    [Fact]
    public async Task A_tenant_sender_applies_only_in_a_domain_the_operator_listed()
    {
        var tenant = new Dictionary<(Guid, string), string> { [(TenantA, MailSettings.SenderAddress)] = "hello@shop.example.org" };

        var refused = (await Resolver(Configured(), tenant).ResolveAsync(TenantA, default)).Mail!;
        Assert.Equal("noreply@example.com", refused.FromAddress);

        var settings = Configured();
        settings[MailSettings.TenantDomains] = " Shop.Example.org , other.example";
        var allowed = (await Resolver(settings, tenant).ResolveAsync(TenantA, default)).Mail!;
        Assert.Equal("hello@shop.example.org", allowed.FromAddress);

        settings[MailSettings.TenantDomains] = "example.org";
        Assert.Equal("noreply@example.com", (await Resolver(settings, tenant).ResolveAsync(TenantA, default)).Mail!.FromAddress);
    }

    [Fact]
    public void The_retention_cannot_be_shorter_than_the_time_a_key_is_kept()
    {
        Assert.Throws<InvalidOperationException>(() => new MailOptions { Retention = TimeSpan.FromDays(6) }.Validate());
        new MailOptions { Retention = TimeSpan.FromDays(7) }.Validate();
    }

    [Fact]
    public async Task A_development_relay_is_used_in_Development_while_no_host_is_set_and_needs_no_other_setting()
    {
        var resolved = (await Resolver([], environment: "Development", relay: Catcher).ResolveAsync(TenantA, default)).Mail!;

        Assert.Equal("localhost", resolved.Smtp.Host);
        Assert.Equal(2525, resolved.Smtp.Port);
        Assert.False(resolved.Smtp.StartTls);
        Assert.Null(resolved.Smtp.User);
        Assert.Equal("noreply@example.test", resolved.FromAddress);

        // A sender the settings hold still wins over the relay's.
        var settings = new Dictionary<string, string> { [MailSettings.SenderAddress] = "shop@example.test", [MailSettings.SenderName] = "Shop" };
        var own = (await Resolver(settings, environment: "Development", relay: Catcher).ResolveAsync(null, default)).Mail!;
        Assert.Equal("shop@example.test", own.FromAddress);
        Assert.Equal("Shop", own.FromName);
    }

    [Fact]
    public async Task A_development_relay_keeps_the_tenant_sender_rule_of_the_operators_relay()
    {
        var tenant = new Dictionary<(Guid, string), string> { [(TenantA, MailSettings.SenderAddress)] = "hello@shop.example.org" };

        // The tenant's domain is not listed: the relay's own sender applies, as the global sender would for an operator's relay.
        var refused = (await Resolver([], tenant, "Development", Catcher).ResolveAsync(TenantA, default)).Mail!;
        Assert.Equal("noreply@example.test", refused.FromAddress);

        var listed = new Dictionary<string, string> { [MailSettings.TenantDomains] = "shop.example.org" };
        var allowed = (await Resolver(listed, tenant, "Development", Catcher).ResolveAsync(TenantA, default)).Mail!;
        Assert.Equal("hello@shop.example.org", allowed.FromAddress);
    }

    [Fact]
    public async Task A_development_relay_is_ignored_outside_Development_and_when_the_operator_set_a_host()
    {
        Assert.Equal(MailFailure.NotConfigured, (await Resolver([], environment: "Production", relay: Catcher).ResolveAsync(TenantA, default)).Failure);
        Assert.Equal(MailFailure.NotConfigured, (await Resolver([], environment: "Staging", relay: Catcher).ResolveAsync(TenantA, default)).Failure);
        Assert.Equal(MailFailure.NotConfigured, (await Resolver([], environment: "Development", relay: MailDevelopmentRelay.Off).ResolveAsync(TenantA, default)).Failure);

        var resolved = (await Resolver(Configured(), environment: "Development", relay: Catcher).ResolveAsync(TenantA, default)).Mail!;
        Assert.Equal("smtp.example.com", resolved.Smtp.Host);
        Assert.Equal("noreply@example.com", resolved.FromAddress);
    }
}

using System;
using System.IO;
using Eolent.Kernel.Links;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>Signed, expiring links for one record (<see cref="IRecordLinkSigner"/>) over the real Data Protection key ring.</summary>
public sealed class RecordLinkTests : IDisposable
{
    private const string Purpose = "helpdesk.ticket";
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static readonly Guid Ticket1 = Guid.Parse("11111111-0000-4000-8000-000000000001");
    private static readonly Guid Ticket2 = Guid.Parse("22222222-0000-4000-8000-000000000002");
    private readonly string _keys = Path.Combine(Path.GetTempPath(), "eolent-keys-" + Guid.NewGuid().ToString("N"));
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 19, 8, 0, 0, TimeSpan.Zero));

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private ServiceProvider Host(string? keys = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddEolentDataProtection(new EolentDataProtectionOptions { ApplicationName = "eolent-tests", KeysPath = keys ?? _keys });
        return services.BuildServiceProvider(validateScopes: true);
    }

    public void Dispose()
    {
        if (Directory.Exists(_keys))
        {
            Directory.Delete(_keys, recursive: true);
        }
    }

    [Fact]
    public void A_link_opens_the_one_record_it_names_until_it_expires()
    {
        using var host = Host();
        var signer = host.GetRequiredService<IRecordLinkSigner>();

        var token = signer.Sign(Purpose, TenantA, Ticket1, TimeSpan.FromDays(30));
        var link = signer.Verify(Purpose, token);

        Assert.Equal(RecordLinkStatus.Valid, link.Status);
        Assert.Equal(TenantA, link.TenantId);
        Assert.Equal(Ticket1, link.RecordId);
        Assert.Equal(_clock.Now.AddDays(30), link.ExpiresAt);
    }

    [Fact]
    public void An_expired_link_says_so_and_still_names_its_record_so_a_fresh_one_can_be_offered()
    {
        using var host = Host();
        var signer = host.GetRequiredService<IRecordLinkSigner>();
        var token = signer.Sign(Purpose, TenantA, Ticket1, TimeSpan.FromDays(30));

        _clock.Now = _clock.Now.AddDays(30).AddSeconds(1);
        var link = signer.Verify(Purpose, token);

        Assert.Equal(RecordLinkStatus.Expired, link.Status);
        Assert.Equal(TenantA, link.TenantId);
        Assert.Equal(Ticket1, link.RecordId);
    }

    [Fact]
    public void A_token_is_for_one_purpose_and_names_nothing_that_can_be_read_or_swapped()
    {
        using var host = Host();
        var signer = host.GetRequiredService<IRecordLinkSigner>();
        var token = signer.Sign(Purpose, TenantA, Ticket1, TimeSpan.FromDays(1));

        Assert.Equal(RecordLinkStatus.Invalid, signer.Verify("files.file", token).Status);
        Assert.DoesNotContain(TenantA.ToString("N"), token, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Ticket1.ToString("N"), token, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(token, signer.Sign(Purpose, TenantB, Ticket2, TimeSpan.FromDays(1)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-token")]
    [InlineData("AAAA")]
    [InlineData("%%%")]
    public void Garbage_is_invalid_and_never_throws(string token)
    {
        using var host = Host();
        var link = host.GetRequiredService<IRecordLinkSigner>().Verify(Purpose, token);

        Assert.Equal(RecordLinkStatus.Invalid, link.Status);
        Assert.Equal(Guid.Empty, link.RecordId);
    }

    [Fact]
    public void A_damaged_token_is_invalid()
    {
        using var host = Host();
        var signer = host.GetRequiredService<IRecordLinkSigner>();
        var token = signer.Sign(Purpose, TenantA, Ticket1, TimeSpan.FromDays(1));
        var damaged = token[..^2] + (token[^2] == 'A' ? "B" : "A") + token[^1];

        Assert.Equal(RecordLinkStatus.Invalid, signer.Verify(Purpose, damaged).Status);
    }

    [Fact]
    public void A_token_of_another_key_ring_is_invalid_and_one_of_the_same_ring_opens_after_a_restart()
    {
        string token;
        using (var first = Host())
        {
            token = first.GetRequiredService<IRecordLinkSigner>().Sign(Purpose, TenantA, Ticket1, TimeSpan.FromDays(1));
        }

        using var sameRing = Host();
        Assert.Equal(RecordLinkStatus.Valid, sameRing.GetRequiredService<IRecordLinkSigner>().Verify(Purpose, token).Status);

        var otherKeys = Path.Combine(Path.GetTempPath(), "eolent-keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var otherRing = Host(otherKeys);
            Assert.Equal(RecordLinkStatus.Invalid, otherRing.GetRequiredService<IRecordLinkSigner>().Verify(Purpose, token).Status);
        }
        finally
        {
            Directory.Delete(otherKeys, recursive: true);
        }
    }

    [Fact]
    public void A_secret_of_the_key_ring_is_not_a_link()
    {
        using var host = Host();
        var secret = host.GetRequiredService<Eolent.Kernel.Settings.ISecretProtector>().Protect(Purpose, "x");

        Assert.Equal(RecordLinkStatus.Invalid, host.GetRequiredService<IRecordLinkSigner>().Verify(Purpose, secret).Status);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(367)]
    public void A_lifetime_of_nothing_or_more_than_a_year_is_refused(int days)
    {
        using var host = Host();

        Assert.Throws<ArgumentOutOfRangeException>(() => host.GetRequiredService<IRecordLinkSigner>().Sign(Purpose, TenantA, Ticket1, TimeSpan.FromDays(days)));
    }

    [Fact]
    public void A_link_needs_a_tenant_a_record_and_a_purpose()
    {
        using var host = Host();
        var signer = host.GetRequiredService<IRecordLinkSigner>();

        Assert.Throws<ArgumentException>(() => signer.Sign(Purpose, Guid.Empty, Ticket1, TimeSpan.FromDays(1)));
        Assert.Throws<ArgumentException>(() => signer.Sign(Purpose, TenantA, Guid.Empty, TimeSpan.FromDays(1)));
        Assert.Throws<ArgumentException>(() => signer.Sign(" ", TenantA, Ticket1, TimeSpan.FromDays(1)));
    }
}

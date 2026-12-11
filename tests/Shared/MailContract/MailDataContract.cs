using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Data;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Mail.Api;
using Eolent.Mail.Application;
using Eolent.Mail.Domain;
using Eolent.Mail.Infrastructure;
using Eolent.Shared.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.Mail.DataContract;

/// <summary>
/// Queuing and delivery of mail on a real database (spec/mail.md): a message exists only once the caller's unit of work committed, a key queues once (per tenant), two dispatchers send a message once,
/// a temporary failure waits and a permanent one ends the message, and an ended message keeps no address, subject or body. The transport is a fake that records what it is given; the SMTP side is
/// tested by the conformance suite against a real catcher.
/// </summary>
public abstract class MailDataContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000a1");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-0000000000b1");

    /// <summary>Configures the provider for the database called <paramref name="database"/>, creating the database and its schema when the provider needs it.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private sealed class FakeTransport : IMailTransport
    {
        public ConcurrentQueue<OutgoingMail> Sent { get; } = new();

        public Func<OutgoingMail, MailSendResult> Answer { get; set; } = static _ => MailSendResult.Ok;

        public Task<MailSendResult> SendAsync(OutgoingMail mail, SmtpSettings smtp, CancellationToken cancellationToken)
        {
            Sent.Enqueue(mail);
            return Task.FromResult(Answer(mail));
        }
    }

    private sealed class Environment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "mail-contract";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class MailContractContext(DbContextOptions<MailContractContext> options, ITenantContext tenant, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, null, models);

    private ServiceProvider Instance(string database, FakeTransport transport, TimeProvider time, string keys)
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory, NullLoggerFactory>();
        services.AddSingleton(time);
        services.AddSingleton<IHostEnvironment>(new Environment());
        services.AddSingleton<IMailTransport>(transport);
        services.AddEolent(b => b.AddModule(new MailModule(new MailOptions { RetryDelay = TimeSpan.FromMinutes(1), MaxAttempts = 3 })));
        services.AddEolentTenancy();
        services.AddSingleton<ISettingStore, InMemorySettingStore>();
        services.AddEolentSettings();
        services.AddEolentData<MailContractContext>((_, o) => UseProvider(o, database));
        services.AddEolentDataProtection(new EolentDataProtectionOptions { ApplicationName = "mail-contract", KeysPath = keys });
        return services.BuildServiceProvider();
    }

    private static async Task ConfigureAsync(ServiceProvider host, bool sender = true)
    {
        await using var scope = host.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettings>();
        await settings.SetAsync(MailSettings.Host, SettingLevel.Global, "smtp.test");
        if (sender)
        {
            await settings.SetAsync(MailSettings.SenderAddress, SettingLevel.Global, "noreply@example.com");
        }
    }

    private static async Task<MailQueueResult> QueueAsync(ServiceProvider host, Guid? tenant, string key, bool commit = true)
    {
        using var ambient = AmbientTenantContext.Use(tenant);
        await using var scope = host.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IMailSender>().QueueAsync(new MailMessage(key, ["ann@example.org"], "Hello", "Plain body"), CancellationToken.None);
        if (commit)
        {
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        return result;
    }

    private static async Task<List<MailMessageRow>> RowsAsync(ServiceProvider host)
    {
        await using var scope = host.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<EolentDbContext>().Set<MailMessageRow>().AsNoTracking().OrderBy(static m => m.CreatedAt).ToListAsync();
    }

    private static async Task<List<string>> OutboxAsync(ServiceProvider host)
    {
        await using var scope = host.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<EolentDbContext>().Outbox.AsNoTracking().Select(static r => r.Json).ToListAsync();
    }

    private ServiceProvider NewHost(FakeTransport transport, TimeProvider? time = null)
    {
        var database = Guid.NewGuid().ToString();
        return Instance(database, transport, time ?? TimeProvider.System, Path.Combine(Path.GetTempPath(), "eolent-mail-contract-" + database));
    }

    [Fact]
    public async Task A_committed_message_is_sent_once_by_two_dispatchers_and_keeps_no_address_afterwards()
    {
        var transport = new FakeTransport();
        await using var one = NewHost(transport);
        await ConfigureAsync(one);
        Assert.Equal(MailQueueResult.Queued, await QueueAsync(one, TenantA, "order-1:confirmation"));

        await Task.WhenAll(one.GetRequiredService<MailDispatcher>().RunOnceAsync(CancellationToken.None), one.GetRequiredService<MailDispatcher>().RunOnceAsync(CancellationToken.None));

        var mail = Assert.Single(transport.Sent);
        Assert.Equal(["ann@example.org"], mail.To);
        Assert.Equal("noreply@example.com", mail.FromAddress);
        Assert.DoesNotContain("order-1", mail.MessageId, StringComparison.Ordinal);
        var row = Assert.Single(await RowsAsync(one));
        Assert.Equal(MailStatus.Sent, row.Status);
        Assert.Null(row.RecipientsJson);
        Assert.Null(row.Subject);
        Assert.Null(row.Text);
        var events = await OutboxAsync(one);
        var sent = Assert.Single(events, static e => e.Contains("mail.message.sent", StringComparison.Ordinal));
        Assert.DoesNotContain("ann@example.org", sent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_message_whose_unit_of_work_did_not_commit_is_never_sent()
    {
        var transport = new FakeTransport();
        await using var host = NewHost(transport);
        await ConfigureAsync(host);
        await QueueAsync(host, TenantA, "lost", commit: false);

        Assert.Equal(0, await host.GetRequiredService<MailDispatcher>().RunOnceAsync(CancellationToken.None));

        Assert.Empty(transport.Sent);
        Assert.Empty(await RowsAsync(host));
    }

    [Fact]
    public async Task A_key_queues_once_per_tenant_and_the_host_has_its_own_keys()
    {
        var transport = new FakeTransport();
        await using var host = NewHost(transport);
        await ConfigureAsync(host);

        Assert.Equal(MailQueueResult.Queued, await QueueAsync(host, TenantA, "same"));
        Assert.Equal(MailQueueResult.AlreadyQueued, await QueueAsync(host, TenantA, "same"));
        Assert.Equal(MailQueueResult.Queued, await QueueAsync(host, TenantB, "same"));
        Assert.Equal(MailQueueResult.Queued, await QueueAsync(host, null, "same"));
        await host.GetRequiredService<MailDispatcher>().RunOnceAsync(CancellationToken.None);

        Assert.Equal(3, transport.Sent.Count);
        Assert.Equal(3, transport.Sent.Select(static m => m.MessageId).Distinct().Count());
        Assert.Contains(await OutboxAsync(host), static e => e.Contains("mail.host-message.sent", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_temporary_failure_waits_and_the_last_attempt_ends_the_message_as_failed()
    {
        var transport = new FakeTransport { Answer = static _ => MailSendResult.Temporary(MailFailure.RelayUnavailable) };
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        await using var host = NewHost(transport, clock);
        await ConfigureAsync(host);
        await QueueAsync(host, TenantA, "retry");
        var dispatcher = host.GetRequiredService<MailDispatcher>();

        Assert.Equal(1, await dispatcher.RunOnceAsync(CancellationToken.None));
        Assert.Equal(MailStatus.Pending, Assert.Single(await RowsAsync(host)).Status);
        Assert.Equal(0, await dispatcher.RunOnceAsync(CancellationToken.None));

        for (var i = 0; i < 5; i++)
        {
            clock.Advance(TimeSpan.FromHours(1));
            await dispatcher.RunOnceAsync(CancellationToken.None);
        }

        var row = Assert.Single(await RowsAsync(host));
        Assert.Equal(MailStatus.Failed, row.Status);
        Assert.Equal(3, row.Attempts);
        Assert.Equal(MailFailure.RelayUnavailable, row.LastReason);
        Assert.Null(row.Text);
        Assert.Equal(3, transport.Sent.Count);
        Assert.Contains(await OutboxAsync(host), static e => e.Contains("mail.message.failed", StringComparison.Ordinal) && e.Contains(MailFailure.RelayUnavailable, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_permanent_failure_ends_the_message_at_once()
    {
        var transport = new FakeTransport { Answer = static _ => MailSendResult.Permanently(MailFailure.Rejected) };
        await using var host = NewHost(transport);
        await ConfigureAsync(host);
        await QueueAsync(host, TenantA, "bounce");

        await host.GetRequiredService<MailDispatcher>().RunOnceAsync(CancellationToken.None);

        var row = Assert.Single(await RowsAsync(host));
        Assert.Equal(MailStatus.Failed, row.Status);
        Assert.Equal(MailFailure.Rejected, row.LastReason);
    }

    [Fact]
    public async Task A_deployment_without_a_relay_or_sender_fails_the_message_as_not_configured()
    {
        var transport = new FakeTransport();
        await using var host = NewHost(transport);
        await QueueAsync(host, TenantA, "nowhere");

        await host.GetRequiredService<MailDispatcher>().RunOnceAsync(CancellationToken.None);

        Assert.Empty(transport.Sent);
        Assert.Equal(MailFailure.NotConfigured, Assert.Single(await RowsAsync(host)).LastReason);
    }

    [Fact]
    public async Task The_prune_job_removes_only_messages_that_ended_before_the_retention_period()
    {
        var transport = new FakeTransport();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        await using var host = NewHost(transport, clock);
        await ConfigureAsync(host);
        await QueueAsync(host, TenantA, "old");
        await host.GetRequiredService<MailDispatcher>().RunOnceAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromDays(20));
        await QueueAsync(host, TenantA, "new");
        await host.GetRequiredService<MailDispatcher>().RunOnceAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromDays(15));

        await using (var scope = host.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<PruneMessagesJob>().RunAsync(new JobContext(PruneMessagesJob.Name, Guid.NewGuid(), null, clock.GetUtcNow(), JobTrigger.Schedule, 1, 1), CancellationToken.None);
        }

        Assert.Equal("new", Assert.Single(await RowsAsync(host)).Key);
    }

    private static Task ConfigureAwait(ServiceProvider host) => ConfigureAsync(host);
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Api;
using Eolent.Identity.Application;
using Eolent.Identity.Domain;
using Eolent.Kernel.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Identity.Tests;

/// <summary>The report of the mapping (hub spec/permissions.md section 2, Checking the mapping): what tokens carried, over the last 90 days.</summary>
public sealed class GroupMappingReportTests : IAsyncDisposable
{
    private static readonly string[] OpsAndOther = ["ops", "other"];

    private readonly IdentityHost _host = new(settings =>
    {
        // The test issuer is the external provider here: every token is mapped; the first operator comes from the bootstrap and is the host administrator.
        settings.Remove("Identity:Issuers:0:Issuer");
        settings["Identity:Bootstrap:HostOperators:0:Issuer"] = TestTokenIssuer.Issuer;
        settings["Identity:Bootstrap:HostOperators:0:Subject"] = "op-1";
        settings["Identity:GroupRoles:HostRoles:ops"] = "Auditor";
        settings["Identity:GroupRoles:TenantRoles:clerks"] = "Clerk";
        settings["Identity:PrincipalCacheDuration"] = "00:00:00";
    });

    private readonly long _start = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private HttpClient Operator(object? groups, int offset = 0)
    {
        var claims = new Dictionary<string, object> { ["sub"] = "op-1", ["iat"] = _start + offset };
        if (groups is not null)
        {
            claims["groups"] = groups;
        }

        return _host.ClientWith(claims, TimeSpan.FromSeconds(50));
    }

    private async Task<JsonElement> ReportWhenAsync(Func<JsonElement, bool> ready)
    {
        // The recorder writes in the background; the report is read again until what the test sent shows (or five seconds pass).
        var recorder = _host.Services.GetRequiredService<GroupMappingRecorder>();
        JsonElement report = default;
        for (var attempt = 0; attempt < 50; attempt++)
        {
            await recorder.FlushAsync(CancellationToken.None);
            var response = await Operator(null, 100).GetAsync("/api/v1/group-mapping");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            report = await IdentityHost.ReadAsync(response);
            if (ready(report))
            {
                return report;
            }

            await Task.Delay(100);
        }

        return report;
    }

    [Fact]
    public async Task A_mapped_group_and_a_group_nothing_maps_show_with_when_they_were_seen()
    {
        Assert.True((await Operator(OpsAndOther).GetAsync("/api/v1/host/operators")).IsSuccessStatusCode);
        var report = await ReportWhenAsync(static r => r.GetProperty("unmappedGroups").GetArrayLength() > 0);

        Assert.Equal(90, report.GetProperty("windowDays").GetInt32());
        Assert.False(report.GetProperty("unmappedTruncated").GetBoolean());
        var other = Assert.Single(report.GetProperty("unmappedGroups").EnumerateArray());
        Assert.Equal("other", other.GetProperty("name").GetString());
        Assert.True(other.GetProperty("tokens").GetInt64() >= 1);
        var ops = report.GetProperty("rows").EnumerateArray().Single(static r => r.GetProperty("group").GetString() == "ops");
        Assert.Equal("host", ops.GetProperty("scope").GetString());
        Assert.Equal("Auditor", ops.GetProperty("role").GetString());
        Assert.True(ops.TryGetProperty("lastSeenAt", out _));
        Assert.False(ops.TryGetProperty("tenantsWithoutRole", out _));
        Assert.False(report.TryGetProperty("externalGrants", out _));
    }

    [Fact]
    public async Task A_mapped_group_that_no_token_carried_has_no_last_seen_time()
    {
        var report = await ReportWhenAsync(static _ => true);
        var clerks = report.GetProperty("rows").EnumerateArray().Single(static r => r.GetProperty("group").GetString() == "clerks");
        Assert.Equal("tenant", clerks.GetProperty("scope").GetString());
        Assert.Equal(0, clerks.GetProperty("holders").GetInt32());
        Assert.False(clerks.TryGetProperty("lastSeenAt", out _));
    }

    [Fact]
    public async Task A_token_without_the_groups_claim_is_counted()
    {
        Assert.True((await Operator(null).GetAsync("/api/v1/host/operators")).IsSuccessStatusCode);
        var report = await ReportWhenAsync(static r => r.GetProperty("tokensWithoutGroups").GetProperty("count").GetInt64() > 0);
        var counted = report.GetProperty("tokensWithoutGroups");
        Assert.Equal("groups", counted.GetProperty("claim").GetString());
        Assert.True(counted.GetProperty("count").GetInt64() >= 1);
        Assert.True(counted.TryGetProperty("lastSeenAt", out _));
    }

    [Fact]
    public async Task Calls_that_start_the_recording_at_the_same_moment_all_get_the_same_answer()
    {
        // The recorder (a request's token) and the report both start the recording when nobody has: the loser of the insert must read what the winner wrote, whatever the provider calls a duplicate key.
        for (var round = 0; round < 25; round++)
        {
            await using var host = new IdentityHost();
            var now = DateTimeOffset.UtcNow;
            // Every caller offers its own time, so a loser that answered with its own instead of reading the winner's row would show.
            var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(caller => Task.Run(async () =>
            {
                await using var scope = host.Services.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<IGroupSightingStore>().EnsureSinceAsync(now.AddSeconds(caller), CancellationToken.None);
            })));
            Assert.Single(answers.Distinct());
            Assert.Contains(answers[0], Enumerable.Range(0, 8).Select(caller => now.AddSeconds(caller)));
        }
    }

    [Fact]
    public async Task Two_updates_for_one_row_in_a_batch_are_written_together_with_the_others()
    {
        // An external check answered once allowed and once denied is two updates of one row; the batch must not be lost with them (the recorder queues updates while it writes, so batches vary).
        await using var scope = _host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IGroupSightingStore>();
        var now = DateTimeOffset.UtcNow;
        await store.EnsureSinceAsync(now, CancellationToken.None);

        Assert.True(await store.UpsertAsync(
            [
                new SightingUpdate(GroupSightingKinds.External, "tenant\ninvoices\nread", 1, true),
                new SightingUpdate(GroupSightingKinds.External, "tenant\ninvoices\nread", 1, false),
                new SightingUpdate(GroupSightingKinds.NoClaim, string.Empty, 1, true),
            ],
            now,
            CancellationToken.None));

        var rows = await store.ListAsync(CancellationToken.None);
        Assert.Equal(2, rows.Single(static r => r.Kind == GroupSightingKinds.External).Tokens);
        Assert.Equal(1, rows.Single(static r => r.Kind == GroupSightingKinds.NoClaim).Tokens);
    }

    [Fact]
    public async Task At_most_200_unmapped_names_are_listed_and_the_report_says_that_older_ones_were_dropped()
    {
        var recorder = _host.Services.GetRequiredService<GroupMappingRecorder>();
        recorder.RecordToken([.. Enumerable.Range(0, 120).Select(static i => $"a-{i}")]);
        recorder.RecordToken([.. Enumerable.Range(0, 120).Select(static i => $"b-{i}")]);
        var report = await ReportWhenAsync(static r => r.GetProperty("unmappedGroups").GetArrayLength() >= 200);
        await Task.Delay(200);
        report = await ReportWhenAsync(static r => r.GetProperty("unmappedTruncated").GetBoolean());
        Assert.Equal(200, report.GetProperty("unmappedGroups").GetArrayLength());
        Assert.True(report.GetProperty("unmappedTruncated").GetBoolean());
    }

    [Fact]
    public async Task The_same_group_is_recorded_once_in_five_minutes_per_instance()
    {
        var recorder = _host.Services.GetRequiredService<GroupMappingRecorder>();
        for (var i = 0; i < 20; i++)
        {
            recorder.RecordToken(["busy"]);
        }

        var report = await ReportWhenAsync(static r => r.GetProperty("unmappedGroups").GetArrayLength() > 0);
        var busy = Assert.Single(report.GetProperty("unmappedGroups").EnumerateArray());
        Assert.Equal(1, busy.GetProperty("tokens").GetInt64());
    }

    [Fact]
    public async Task A_long_group_name_is_cut_at_200_characters()
    {
        var recorder = _host.Services.GetRequiredService<GroupMappingRecorder>();
        recorder.RecordToken([new string('x', 500)]);
        var report = await ReportWhenAsync(static r => r.GetProperty("unmappedGroups").GetArrayLength() > 0);
        Assert.Equal(200, Assert.Single(report.GetProperty("unmappedGroups").EnumerateArray()).GetProperty("name").GetString()!.Length);
    }

    [Fact]
    public async Task Rows_nobody_touched_for_90_days_are_dropped()
    {
        var recorder = _host.Services.GetRequiredService<GroupMappingRecorder>();
        recorder.RecordToken(["old"]);
        await ReportWhenAsync(static r => r.GetProperty("unmappedGroups").GetArrayLength() > 0);
        using var scope = _host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IGroupSightingStore>();
        Assert.True(await store.PruneAsync(DateTimeOffset.UtcNow.AddDays(1), CancellationToken.None) >= 1);
        var rows = await store.ListAsync(CancellationToken.None);
        Assert.DoesNotContain(rows, static r => r.Name == "old");
        Assert.Contains(rows, static r => r.Kind == Domain.GroupSightingKinds.Since);
    }
}

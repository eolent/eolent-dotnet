using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Tests;

/// <summary>Warnings that a person may confirm (hub spec/warnings.md).</summary>
public sealed class WarningsTests
{
    private const string Name = "Sales.Order.NameExists";
    private const string Plain = "Sales.Order.Large";

    private readonly Deployment _deployment = new();

    private sealed class Deployment : IModuleCatalog, IPermissionChecker, ICallerAccessor
    {
        public IReadOnlyList<ModuleManifest> Manifests { get; } =
        [
            ManifestLoader.Load(
                """
                { "manifestVersion": "0.2", "name": "sales", "version": "0.1.0", "permissions": [ { "name": "Sales.Orders.Confirm" } ],
                  "errors": [ { "code": "Sales.Order.NameExists", "status": 400, "warning": true, "permission": "Sales.Orders.Confirm" }, { "code": "Sales.Order.Large", "status": 400, "warning": true }, { "code": "Sales.Order.Wrong", "status": 400 } ] }
                """,
                "sales"),
        ];

        public Caller? Current { get; private set; } = new(PrincipalKind.User, Guid.NewGuid(), Guid.NewGuid());

        public ModuleManifest? Find(string name) => Manifests.FirstOrDefault(m => m.Name == name);

        public Task<IReadOnlySet<string>> GetEffectivePermissionsAsync(Caller caller, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> HasAsync(Caller caller, string permission, CancellationToken cancellationToken) => Task.FromResult(Holds);

        public Task RequireAsync(Caller caller, string permission, CancellationToken cancellationToken) => throw new NotSupportedException();

        public bool Holds { get; set; } = true;
    }

    private async Task<ValidationItem?> AskAsync(WarningRecord record, string code, params object?[] facts)
    {
        var services = new ServiceCollection().AddSingleton<IModuleCatalog>(_deployment).AddSingleton<IPermissionChecker>(_deployment).AddSingleton<ICallerAccessor>(_deployment).BuildServiceProvider();
        var problems = new List<ValidationItem>();
        await new Warnings(services).AddAsync(problems, record, code, facts, "/name", cancellationToken: CancellationToken.None);
        return problems.SingleOrDefault();
    }

    [Fact]
    public async Task The_key_names_the_rule_the_facts_and_a_record_that_exists()
    {
        using var confirmation = AmbientConfirmation.Use([]);
        var record = Guid.NewGuid();
        var key = (await AskAsync(WarningRecord.Existing(record), Name, "a", 10m))!.Confirm!;

        Assert.Matches("^[!-+\\x2D-~]{1,200}$", key);
        Assert.Equal(key, (await AskAsync(WarningRecord.Existing(record), Name, "a", 10.00m))!.Confirm);
        Assert.NotEqual(key, (await AskAsync(WarningRecord.Existing(record), Name, "b", 10m))!.Confirm);
        Assert.NotEqual(key, (await AskAsync(WarningRecord.Existing(record), Plain, "a", 10m))!.Confirm);
        Assert.NotEqual(key, (await AskAsync(WarningRecord.Existing(Guid.NewGuid()), Name, "a", 10m))!.Confirm);
        // A record that is being created has another id on every request.
        Assert.Equal((await AskAsync(WarningRecord.New(Guid.NewGuid()), Name, "a"))!.Confirm, (await AskAsync(WarningRecord.New(Guid.NewGuid()), Name, "a"))!.Confirm);
    }

    [Fact]
    public async Task A_key_that_was_sent_passes_and_only_for_a_caller_who_may_confirm()
    {
        var record = WarningRecord.New(Guid.NewGuid());
        string key;
        using (AmbientConfirmation.Use([]))
        {
            key = (await AskAsync(record, Name, "a"))!.Confirm!;
        }

        using var confirmation = AmbientConfirmation.Use(AmbientConfirmation.Parse([$"other, {key}"]));
        Assert.Null(await AskAsync(record, Name, "a"));

        _deployment.Holds = false;
        var item = await AskAsync(record, Name, "a");
        Assert.Equal(Name, item!.Code);
        Assert.Null(item.Confirm);
        // A warning with no permission asks only for the operation's.
        Assert.NotNull((await AskAsync(record, Plain, "a"))!.Confirm);
    }

    [Fact]
    public async Task Where_nobody_can_confirm_a_warning_is_an_error()
    {
        Assert.Null((await AskAsync(WarningRecord.New(Guid.NewGuid()), Plain))!.Confirm);
        using (AmbientConfirmation.Use([]))
        using (AmbientConfirmation.Use(null))
        {
            Assert.Null((await AskAsync(WarningRecord.New(Guid.NewGuid()), Plain))!.Confirm);
        }
    }

    [Fact]
    public async Task Only_a_declared_warning_can_be_asked()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => AskAsync(WarningRecord.New(Guid.NewGuid()), "Sales.Order.Wrong"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => AskAsync(WarningRecord.New(Guid.NewGuid()), "Sales.Order.Unknown"));
    }

    [Fact]
    public void Errors_come_before_warnings()
    {
        var error = new EolentValidationException([new ValidationItem("W") { Confirm = "k" }, new ValidationItem("E")]);

        Assert.Equal(["E", "W"], error.Items.Select(static i => i.Code));
    }

    [Theory]
    [InlineData("""{ "code": "Sales.Order.A", "status": 409, "warning": true }""", "400")]
    [InlineData("""{ "code": "Sales.Order.A", "status": 400, "permission": "Sales.Orders.Confirm" }""", "warning")]
    [InlineData("""{ "code": "Sales.Order.A", "status": 400, "warning": true, "permission": "Sales.Orders.Other" }""", "Sales.Orders.Other")]
    [InlineData("""{ "code": "Sales.Order.A", "status": 400, "warning": true, "permission": "Sales.Orders.Host" }""", "Sales.Orders.Host")]
    public void A_warning_that_cannot_work_is_refused_at_load(string error, string said)
    {
        var manifest = $$"""{ "manifestVersion": "0.2", "name": "sales", "version": "0.1.0", "permissions": [ { "name": "Sales.Orders.Confirm" }, { "name": "Sales.Orders.Host", "scope": "host" } ], "errors": [ {{error}} ] }""";

        var exception = Assert.Throws<ManifestException>(() => ManifestLoader.Load(manifest, "sales"));

        Assert.Contains(said, exception.Message, StringComparison.Ordinal);
    }
}

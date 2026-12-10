using System;
using System.Collections.Concurrent;
using System.IO;
using Eolent.Kernel.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>The secrets of records over the real key ring (spec/settings.md section 2a, ADR 0026).</summary>
public sealed class RecordSecretTests : IDisposable
{
    private static readonly SecretColumn Password = new("shop", "Source", "Password", "shop_sources", "Id", true, ["Shop.Sources.Old"]);
    private readonly string _keys = Path.Combine(Path.GetTempPath(), "eolent-record-secrets-" + Guid.NewGuid().ToString("N"));
    private readonly Capture _log = new();
    private readonly ServiceProvider _host;

    public RecordSecretTests()
    {
        var services = new ServiceCollection();
        services.AddLogging(l => l.SetMinimumLevel(LogLevel.Trace).AddProvider(_log));
        services.AddEolentDataProtection(new EolentDataProtectionOptions { ApplicationName = "eolent-tests", KeysPath = _keys });
        services.AddEolentSecretColumn(Password);
        _host = services.BuildServiceProvider(validateScopes: true);
    }

    private RecordSecret Secrets => _host.GetRequiredService<RecordSecret>();

    [Fact]
    public void A_value_is_read_back_for_its_own_row_and_property_only()
    {
        var id = Guid.CreateVersion7();
        var text = Secrets.Protect(Password, id, "hunter2-value");

        Assert.DoesNotContain("hunter2-value", text, StringComparison.Ordinal);
        Assert.Equal("hunter2-value", Secrets.Reveal(Password, id, text));
        Assert.Null(Secrets.Reveal(Password, Guid.CreateVersion7(), text));
        Assert.Null(Secrets.Reveal(Password with { Property = "Token" }, id, text));
        Assert.Null(Secrets.Reveal(Password with { Entity = "Environment" }, id, text));
        Assert.Equal($"Record:shop.Source.Password:{id}", Password.PurposeFor(id));
    }

    [Fact]
    public void A_legacy_value_is_read_and_marked_for_rewriting()
    {
        var id = Guid.CreateVersion7();
        var text = _host.GetRequiredService<ISecretProtector>().Protect("Shop.Sources.Old", "old-value");

        var reading = Secrets.Read(Password, id, text);

        Assert.NotNull(reading);
        Assert.Equal("old-value", reading.Value);
        Assert.True(reading.Legacy);
        Assert.True(reading.NeedsReencryption);
        Assert.DoesNotContain("old-value", reading.ToString(), StringComparison.Ordinal);
        Assert.Null(Secrets.Read(Password with { LegacyPurposes = null }, id, text));
    }

    [Fact]
    public void An_unreadable_value_is_logged_with_its_row_and_property_and_never_with_a_text()
    {
        var id = Guid.CreateVersion7();
        var text = Secrets.Protect(Password, Guid.CreateVersion7(), "never-logged-value");

        Assert.Null(Secrets.Reveal(Password, id, text));

        // Data Protection traces the purpose (which names the row) at the lowest level; the helper's own warning is the one line about a value that cannot be read.
        var line = Assert.Single(_log.Lines, l => l.Contains("cannot be decrypted", StringComparison.Ordinal));
        Assert.Contains(id.ToString(), line, StringComparison.Ordinal);
        Assert.Contains("Password", line, StringComparison.Ordinal);
        Assert.DoesNotContain(_log.Lines, l => l.Contains(text, StringComparison.Ordinal) || l.Contains("never-logged-value", StringComparison.Ordinal));
        var refused = Assert.Throws<ArgumentException>(() => Secrets.Protect(Password, id, string.Empty));
        Assert.DoesNotContain(text, refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Registering_a_column_marks_the_module_as_one_that_stores_secrets()
        => Assert.Contains(_host.GetServices<SecretStorage>(), static s => s.Module == "shop");

    [Fact]
    public void A_column_registered_twice_is_kept_once()
    {
        var services = new ServiceCollection();
        services.AddEolentSecretColumn(Password);
        services.AddEolentSecretColumn(Password with { LegacyPurposes = null });

        Assert.Single(services, static d => d.ServiceType == typeof(SecretColumn));
    }

    public void Dispose()
    {
        _host.Dispose();
        if (Directory.Exists(_keys))
        {
            Directory.Delete(_keys, recursive: true);
        }
    }

    private sealed class Capture : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Enqueue(formatter(state, exception) + " " + exception);

        public void Dispose()
        {
        }
    }
}

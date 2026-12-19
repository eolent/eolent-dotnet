using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Links;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Eolent.Kernel.AspNetCore;

/// <summary>Where the Data Protection key ring is kept (configuration section <c>Eolent:DataProtection</c>).</summary>
public sealed class EolentDataProtectionOptions
{
    /// <summary>
    /// The application name that isolates this application's keys. Every instance of the application must use the same name and the same key ring, or one instance cannot read
    /// what another wrote (secrets, list cursors). Default <c>eolent</c>.
    /// </summary>
    public string ApplicationName { get; set; } = "eolent";

    /// <summary>
    /// The folder the key ring is kept in. It must outlive the container (a volume) and be backed up with the database: a secret whose key is lost cannot be read again. Required in
    /// Production when the application stores secrets.
    /// </summary>
    public string? KeysPath { get; set; }

    /// <summary>An X.509 certificate (PFX file) that encrypts the keys at rest, kept apart from the key folder; optional.</summary>
    public string? CertificatePath { get; set; }

    /// <summary>The password of <see cref="CertificatePath"/>, from the environment or the platform's secret store, never from a committed file.</summary>
    public string? CertificatePassword { get; set; }
}

/// <summary>Registers ASP.NET Core Data Protection with a kept key ring, and the <see cref="ISecretProtector"/> over it.</summary>
public static class EolentDataProtectionServiceCollectionExtensions
{
    /// <summary>
    /// Adds Data Protection with the key ring of <paramref name="configuration"/> (the section <c>Eolent:DataProtection</c>: <c>ApplicationName</c>, <c>KeysPath</c>,
    /// <c>CertificatePath</c>, <c>CertificatePassword</c>) and the <see cref="ISecretProtector"/> that secret settings and webhook secrets use. A Production host that stores secrets
    /// (an installed module declares a secret setting, or a module registers a <see cref="SecretStorage"/>) refuses to start without <c>KeysPath</c>: keys that live only in the container would make
    /// every stored secret unreadable after the next deployment.
    /// </summary>
    public static IServiceCollection AddEolentDataProtection(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new EolentDataProtectionOptions();
        configuration.GetSection("Eolent:DataProtection").Bind(options);
        return services.AddEolentDataProtection(options);
    }

    /// <summary>Adds Data Protection with the key ring of <paramref name="options"/>; see the overload that reads the configuration.</summary>
    public static IServiceCollection AddEolentDataProtection(this IServiceCollection services, EolentDataProtectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ApplicationName);
        var builder = services.AddDataProtection().SetApplicationName(options.ApplicationName);
        if (!string.IsNullOrWhiteSpace(options.KeysPath))
        {
            builder.PersistKeysToFileSystem(new DirectoryInfo(options.KeysPath));
            if (!string.IsNullOrWhiteSpace(options.CertificatePath))
            {
                builder.ProtectKeysWithCertificate(X509CertificateLoader.LoadPkcs12FromFile(options.CertificatePath, options.CertificatePassword));
            }
        }
        else if (!string.IsNullOrWhiteSpace(options.CertificatePath))
        {
            throw new InvalidOperationException("Eolent:DataProtection:CertificatePath protects a kept key ring: set Eolent:DataProtection:KeysPath as well.");
        }

        services.AddSingleton(options);
        services.TryAddSingleton<ISecretProtector, DataProtectionSecretProtector>();
        services.TryAddSingleton<IRecordLinkSigner>(sp => new DataProtectionRecordLinkSigner(sp.GetRequiredService<IDataProtectionProvider>(), sp.GetService<TimeProvider>()));
        services.AddHostedService<KeyRingCheck>();
        return services;
    }
}

/// <summary>The <see cref="ISecretProtector"/> over ASP.NET Core Data Protection, one protector per purpose under <c>Eolent.Secrets.v1</c>.</summary>
internal sealed class DataProtectionSecretProtector : ISecretProtector
{
    private const string Root = "Eolent.Secrets.v1";
    private readonly IDataProtectionProvider _provider;

    public DataProtectionSecretProtector(IDataProtectionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
    }

    public string Protect(string purpose, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(purpose);
        ArgumentNullException.ThrowIfNull(value);
        return WebEncoders.Base64UrlEncode(_provider.CreateProtector(Root, purpose).Protect(Encoding.UTF8.GetBytes(value)));
    }

    public bool TryUnprotect(string purpose, string protectedValue, out string value, out bool needsReencryption)
    {
        ArgumentException.ThrowIfNullOrEmpty(purpose);
        value = string.Empty;
        needsReencryption = false;
        if (string.IsNullOrEmpty(protectedValue))
        {
            return false;
        }

        try
        {
            var bytes = WebEncoders.Base64UrlDecode(protectedValue);
            var protector = _provider.CreateProtector(Root, purpose);
            if (protector is IPersistedDataProtector persisted)
            {
                var plain = persisted.DangerousUnprotect(bytes, ignoreRevocationErrors: false, out var requiresMigration, out _);
                needsReencryption = requiresMigration;
                value = Encoding.UTF8.GetString(plain);
            }
            else
            {
                value = Encoding.UTF8.GetString(protector.Unprotect(bytes));
            }

            return true;
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            // The exception's message names the key id at most, never the value; it is not passed on, so nothing about the value leaves this method.
            return false;
        }
    }
}

/// <summary>Stops a Production host that stores secrets but keeps its key ring only in the container.</summary>
internal sealed class KeyRingCheck : IHostedService
{
    private readonly EolentDataProtectionOptions _options;
    private readonly IHostEnvironment _environment;
    private readonly IDataProtectionProvider _provider;
    private readonly IModuleCatalog? _modules;
    private readonly IEnumerable<SecretStorage> _storages;

    public KeyRingCheck(EolentDataProtectionOptions options, IHostEnvironment environment, IDataProtectionProvider provider, IEnumerable<SecretStorage> storages, IModuleCatalog? modules = null)
    {
        _storages = storages;
        _options = options;
        _environment = environment;
        _provider = provider;
        _modules = modules;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_environment.IsProduction() && string.IsNullOrWhiteSpace(_options.KeysPath) && (StoresSecrets(_modules) || _storages.Any()))
        {
            throw new InvalidOperationException(
                "This application stores secrets (a secret setting or webhook subscriptions), so its Data Protection key ring must be kept: set Eolent:DataProtection:KeysPath to a folder "
                + "on a volume that is backed up with the database. Without it every secret becomes unreadable when the container is replaced.");
        }

        if (!string.IsNullOrWhiteSpace(_options.KeysPath))
        {
            // The first protection creates the key ring's first key now, not at the first secret: a key folder the process cannot write stops the start (a volume with the wrong owner),
            // and a backup taken before any secret was written already holds the key.
            try
            {
                _provider.CreateProtector("Eolent.KeyRing.Check").Protect([1]);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
            {
                throw new InvalidOperationException($"The Data Protection key ring in \"{_options.KeysPath}\" cannot be written: {exception.Message}", exception);
            }
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    internal static bool StoresSecrets(IModuleCatalog? modules)
        => modules is not null && modules.Manifests.Any(static m => m.Settings.Any(static s => s.ValueType == ManifestValueType.Secret));
}

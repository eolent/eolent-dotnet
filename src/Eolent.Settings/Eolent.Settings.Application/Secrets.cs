using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Jobs;

namespace Eolent.Settings.Application;

/// <summary>Rewrites stored secret values that were protected with a key that is no longer the current one of the key ring.</summary>
public interface ISecretReencryption
{
    /// <summary>
    /// Re-encrypts at most <paramref name="batchSize"/> values of the current tenant (<paramref name="host"/> false) or of the deployment (true) and returns what it found. A value that cannot be
    /// decrypted is left as it is and counted, so an operator sees it in the log.
    /// </summary>
    Task<ReencryptionResult> ReencryptAsync(bool host, int batchSize, CancellationToken cancellationToken);
}

/// <summary>What one round of re-encryption did.</summary>
/// <param name="Rewritten">Values written again with the current key.</param>
/// <param name="Unreadable">Values that cannot be decrypted (their key is gone).</param>
/// <param name="More">True when the round stopped at the batch size and more values may wait.</param>
public sealed record ReencryptionResult(int Rewritten, int Unreadable, bool More);

/// <summary>
/// <c>Settings.Secrets.Reencrypt</c> (per tenant) and <c>Settings.HostSecrets.Reencrypt</c> (host): write every secret value that uses an older key of the key ring again with the current key
/// (ADR 0020 decision 2), so an old key can be removed once no value uses it. Safe to repeat; a value written meanwhile is written with the current key anyway.
/// </summary>
public sealed class ReencryptSecretsJob : IJob
{
    /// <summary>The job of the tenants' values.</summary>
    public const string TenantJob = "Settings.Secrets.Reencrypt";

    /// <summary>The job of the deployment's values.</summary>
    public const string HostJob = "Settings.HostSecrets.Reencrypt";

    private const int Batch = 200;
    private readonly ISecretReencryption _reencryption;

    /// <summary>Creates the job.</summary>
    public ReencryptSecretsJob(ISecretReencryption reencryption)
    {
        ArgumentNullException.ThrowIfNull(reencryption);
        _reencryption = reencryption;
    }

    /// <inheritdoc />
    public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var host = context.TenantId is null;
        ReencryptionResult result;
        do
        {
            result = await _reencryption.ReencryptAsync(host, Batch, cancellationToken).ConfigureAwait(false);
        }
        while (result.More && result.Rewritten > 0);
    }
}

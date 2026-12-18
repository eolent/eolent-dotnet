using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Cli.Hosting;

/// <summary>What the command line keeps of one sign-in at one Console.</summary>
public sealed class StoredLogin
{
    /// <summary>The Console's address, without a trailing slash.</summary>
    public string Server { get; set; } = string.Empty;

    /// <summary>The identity provider's token endpoint, where the refresh goes.</summary>
    public string TokenEndpoint { get; set; } = string.Empty;

    /// <summary>The public client the sign-in was made with.</summary>
    public string ClientId { get; set; } = string.Empty;

    /// <summary>The access token; it expires at <see cref="ExpiresAt"/>.</summary>
    public string AccessToken { get; set; } = string.Empty;

    /// <summary>When the access token ends.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>The refresh token, when the provider gave one.</summary>
    public string? RefreshToken { get; set; }

    /// <summary>The scopes of the sign-in.</summary>
    public string Scope { get; set; } = string.Empty;
}

/// <summary>
/// The sign-ins of this computer, in <c>credentials.json</c> in the home folder of the command line, one per Console. The file and the folder can be read by the person alone (0600 and 0700
/// where the system has such modes): a token is as good as a password, and it is never in the folder of an application, where it could be packed or committed.
/// </summary>
public sealed class CredentialStore(HostingEnvironment environment)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private string FilePath => Path.Combine(environment.HomeFolder, "credentials.json");

    /// <summary>Every stored sign-in.</summary>
    public IReadOnlyList<StoredLogin> All() => Read();

    /// <summary>The sign-in for a Console, or null.</summary>
    public StoredLogin? Find(string server) => Read().Find(l => string.Equals(l.Server, Normalize(server), StringComparison.OrdinalIgnoreCase));

    /// <summary>Stores a sign-in, replacing the one for the same Console.</summary>
    public void Save(StoredLogin login)
    {
        ArgumentNullException.ThrowIfNull(login);
        var all = Read();
        all.RemoveAll(l => string.Equals(l.Server, login.Server, StringComparison.OrdinalIgnoreCase));
        all.Add(login);
        Write(all);
    }

    /// <summary>Removes the sign-in for a Console; false when there was none.</summary>
    public bool Remove(string server)
    {
        var all = Read();
        var removed = all.RemoveAll(l => string.Equals(l.Server, Normalize(server), StringComparison.OrdinalIgnoreCase)) > 0;
        if (removed)
        {
            Write(all);
        }

        return removed;
    }

    /// <summary>The Console's address as it is kept: no trailing slash, no path.</summary>
    public static string Normalize(string server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return server.Trim().TrimEnd('/');
    }

    /// <summary>
    /// A token for a Console: <c>EOLENT_TOKEN</c> when it is set (a build server's own token, which skips the stored sign-in), else the stored access token, renewed with the refresh token when
    /// it ends within a minute. Null when there is no sign-in; throws <see cref="LoginException"/> when the renewal is refused (the person has to sign in again).
    /// </summary>
    public async Task<string?> TokenAsync(string server, CancellationToken cancellationToken)
    {
        if (environment.Variable("EOLENT_TOKEN") is { Length: > 0 } fixedToken)
        {
            return fixedToken;
        }

        var login = Find(server);
        if (login is null)
        {
            return null;
        }

        if (login.ExpiresAt - environment.Now() > TimeSpan.FromMinutes(1))
        {
            return login.AccessToken;
        }

        if (string.IsNullOrEmpty(login.RefreshToken))
        {
            throw new LoginException("The sign-in has ended and the provider gave no refresh token. Run `eolent login " + login.Server + "` again.");
        }

        var renewed = await DeviceLogin.RefreshAsync(environment, login, cancellationToken).ConfigureAwait(false);
        Save(renewed);
        return renewed.AccessToken;
    }

    private List<StoredLogin> Read()
    {
        if (!File.Exists(FilePath))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<StoredLogin>>(File.ReadAllText(FilePath), Json) ?? [];
        }
        catch (JsonException)
        {
            throw new LoginException($"{FilePath} is not readable as the command line's sign-ins. Delete it and run `eolent login` again.");
        }
    }

    private void Write(List<StoredLogin> all)
    {
        Directory.CreateDirectory(environment.HomeFolder);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(environment.HomeFolder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Created with the narrow mode from the start, so that no moment exists in which another user could read it.
        var temporary = FilePath + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(temporary, options))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(JsonSerializer.Serialize(all, Json));
        }

        File.Move(temporary, FilePath, overwrite: true);
    }
}

/// <summary>A sign-in that cannot be made, read or renewed; the message says what to do.</summary>
public sealed class LoginException : Exception
{
    /// <summary>Creates it.</summary>
    public LoginException(string message)
        : base(message)
    {
    }

    /// <summary>Creates it.</summary>
    public LoginException(string message, Exception inner)
        : base(message, inner)
    {
    }

    /// <summary>Creates it.</summary>
    public LoginException()
    {
    }
}

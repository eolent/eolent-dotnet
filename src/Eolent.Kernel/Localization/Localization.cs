using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jeffijoe.MessageFormat;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.Kernel.Localization;

/// <summary>Where the messages of the cultures come from: the resource files of every module and of the platform, merged by culture.</summary>
public interface IMessageCatalog
{
    /// <summary>The cultures that have at least one message, with the spelling of their files.</summary>
    IReadOnlyCollection<string> Cultures { get; }

    /// <summary>The message for the key in exactly this culture, or null. No fallback.</summary>
    string? Find(string culture, string key);

    /// <summary>The <c>defaultCulture</c> of the module that owns the key, which has every key the module's manifest names; <c>en</c> for platform keys; null for an unknown key.</summary>
    string? DefaultCultureOf(string key);

    /// <summary>Every key of every module and of the platform.</summary>
    IReadOnlyCollection<string> Keys { get; }
}

/// <summary>The default cultures that the settings system supplies (spec/localization.md section 5, steps 3 and 4).</summary>
public interface IDefaultCultureProvider
{
    /// <summary>The deployment's default culture: the global value of <c>Localization.DefaultCulture</c>, <c>en</c> unless the deployment sets it.</summary>
    Task<string> GetDeploymentDefaultAsync(CancellationToken cancellationToken);

    /// <summary>The default culture of a tenant (its value of the setting), or null when none is resolved or the tenant sets none.</summary>
    Task<string?> GetTenantDefaultAsync(Guid? tenantId, CancellationToken cancellationToken);
}

/// <summary>The default culture without a settings system: always <c>en</c> (or the culture it is given), and no tenant default.</summary>
public sealed class FixedDefaultCultureProvider : IDefaultCultureProvider
{
    private readonly string _deploymentDefault;

    /// <summary>Creates the provider.</summary>
    public FixedDefaultCultureProvider(string deploymentDefault = "en")
    {
        ArgumentException.ThrowIfNullOrEmpty(deploymentDefault);
        _deploymentDefault = deploymentDefault;
    }

    /// <inheritdoc />
    public Task<string> GetDeploymentDefaultAsync(CancellationToken cancellationToken) => Task.FromResult(_deploymentDefault);

    /// <inheritdoc />
    public Task<string?> GetTenantDefaultAsync(Guid? tenantId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
}

/// <summary>A message in a culture. <see cref="Culture"/> is the culture that supplied the text, for <c>Content-Language</c>.</summary>
/// <param name="Text">The formatted message.</param>
/// <param name="Culture">The culture of the file the text came from.</param>
public sealed record LocalizedText(string Text, string Culture);

/// <summary>What a request says about the language, resolved once: the culture chosen from <c>Accept-Language</c> and the default cultures of the tenant and the deployment.</summary>
/// <param name="ChosenCulture">The culture chosen with <see cref="IMessageLocalizer.ChooseCulture"/>, or null when none matched.</param>
/// <param name="TenantId">The tenant of the request, or null.</param>
/// <param name="TenantDefaultCulture">The tenant's default culture (step 3 of the fallback), or null.</param>
/// <param name="DeploymentDefaultCulture">The deployment's default culture (step 4), <c>en</c> unless the deployment sets it.</param>
public sealed record LocalizationContext(string? ChosenCulture, Guid? TenantId = null, string? TenantDefaultCulture = null, string DeploymentDefaultCulture = "en")
{
    /// <summary>No preference: the fallback starts at the tenant or deployment default.</summary>
    public static LocalizationContext None { get; } = new((string?)null);
}

/// <summary>Finds and formats messages with the per-key fallback of spec/localization.md section 5.</summary>
public interface IMessageLocalizer
{
    /// <summary>Chooses the culture of a request from its <c>Accept-Language</c> header, or null when no listed culture has messages.</summary>
    string? ChooseCulture(string? acceptLanguage);

    /// <summary>
    /// The message for <paramref name="key"/>: from the chosen culture, its parents, the tenant default, the deployment default, <c>en</c>,
    /// then the module's own default culture; the first that has the key and can be formatted with <paramref name="arguments"/>. A message
    /// that declares an argument the caller did not supply is skipped (never shown with a placeholder). Null when no culture supplies it.
    /// </summary>
    LocalizedText? Localize(string key, LocalizationContext context, IReadOnlyDictionary<string, object?>? arguments = null);

    /// <summary>Like <see cref="Localize"/> but a UI label with no message in any culture is the key itself.</summary>
    LocalizedText LocalizeOrKey(string key, LocalizationContext context, IReadOnlyDictionary<string, object?>? arguments = null);

    /// <summary>
    /// Every message for a culture with the fallback applied, except the tenant step (spec/localization.md section 6). <paramref name="deploymentDefault"/> is the
    /// deployment default culture (from <see cref="IDefaultCultureProvider.GetDeploymentDefaultAsync"/>), the same step 4 the server chain uses.
    /// </summary>
    IReadOnlyDictionary<string, string> All(string culture, string deploymentDefault = "en");
}

/// <summary>The default <see cref="IMessageLocalizer"/>.</summary>
public sealed partial class MessageLocalizer : IMessageLocalizer
{
    /// <summary>The BCP 47 tag for an undetermined language: the culture of a key that no file translates, so it is never mistaken for a translation.</summary>
    public const string UntranslatedCulture = "und";

    private readonly IMessageCatalog _catalog;
    private readonly ILogger<MessageLocalizer> _logger;
    private readonly ConcurrentDictionary<string, MessageFormatter> _formatters = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates the localizer.</summary>
    public MessageLocalizer(IMessageCatalog catalog, ILogger<MessageLocalizer>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        _catalog = catalog;
        _logger = logger ?? NullLogger<MessageLocalizer>.Instance;
    }

    /// <inheritdoc />
    public string? ChooseCulture(string? acceptLanguage) => CultureNegotiator.Choose(acceptLanguage, _catalog.Cultures);

    /// <inheritdoc />
    public LocalizedText? Localize(string key, LocalizationContext context, IReadOnlyDictionary<string, object?>? arguments = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var culture in Chain(key, context.ChosenCulture, context.TenantDefaultCulture, context.DeploymentDefaultCulture))
        {
            var message = _catalog.Find(culture, key);
            if (message is null)
            {
                continue;
            }

            var text = Format(key, culture, message, arguments);
            if (text is not null)
            {
                return new LocalizedText(text, culture);
            }
        }

        return null;
    }

    /// <inheritdoc />
    public LocalizedText LocalizeOrKey(string key, LocalizationContext context, IReadOnlyDictionary<string, object?>? arguments = null)
        => Localize(key, context, arguments) ?? new LocalizedText(key, UntranslatedCulture);

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> All(string culture, string deploymentDefault = "en")
    {
        ArgumentException.ThrowIfNullOrEmpty(culture);
        ArgumentException.ThrowIfNullOrEmpty(deploymentDefault);
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in _catalog.Keys)
        {
            // Messages with arguments cannot be formatted for the frontend, which formats them itself: the raw ICU message is returned.
            foreach (var candidate in Chain(key, culture, null, deploymentDefault))
            {
                var message = _catalog.Find(candidate, key);
                if (message is not null)
                {
                    result[key] = message;
                    break;
                }
            }
        }

        return result;
    }

    private IEnumerable<string> Chain(string key, string? chosen, string? tenantDefault, string deploymentDefault)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> Steps()
        {
            if (chosen is not null)
            {
                foreach (var culture in CultureNegotiator.WithParents(chosen))
                {
                    yield return culture;
                }
            }

            if (tenantDefault is not null)
            {
                yield return tenantDefault;
            }

            yield return deploymentDefault;
            yield return "en";
            if (_catalog.DefaultCultureOf(key) is { } own)
            {
                yield return own;
            }
        }

        foreach (var step in Steps())
        {
            // A culture is matched to the spelling of its file (case-insensitive) and used once.
            var available = CultureNegotiator.MatchTag(step, _catalog.Cultures);
            if (available is not null && seen.Add(available))
            {
                yield return available;
            }
        }
    }

    private string? Format(string key, string culture, string message, IReadOnlyDictionary<string, object?>? arguments)
    {
        // Every argument the message declares must be supplied and not null (the library would show a null as 0 or an empty text): otherwise
        // this culture does not supply the text and the next one is tried. A message that cannot be parsed supplies nothing either.
        var declared = MessageSyntax.Arguments(message);
        if (declared is null)
        {
            LogUnreadable(key, culture);
            return null;
        }

        if (declared.Any(name => arguments is null || !arguments.TryGetValue(name, out var value) || value is null))
        {
            return null;
        }

        try
        {
            var formatter = _formatters.GetOrAdd(culture, static c => new MessageFormatter(true, ToCulture(c)));
            return formatter.FormatMessage(message, arguments ?? new Dictionary<string, object?>(), ToCulture(culture));
        }
        catch (Exception exception) when (exception is MessageFormatterException or ArgumentException or KeyNotFoundException or FormatException or InvalidCastException or ArithmeticException or NotSupportedException or InvalidOperationException or IndexOutOfRangeException)
        {
            LogFormatFailed(exception, key, culture);
            // An argument the caller did not supply, or a message the formatter cannot read: this culture does not supply the text.
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The message {Key} in culture {Culture} cannot be parsed and is skipped; the next culture supplies the text")]
    private partial void LogUnreadable(string key, string culture);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The message {Key} in culture {Culture} could not be formatted and is skipped; the next culture supplies the text")]
    private partial void LogFormatFailed(Exception exception, string key, string culture);

    private static CultureInfo ToCulture(string tag)
    {
        try
        {
            return CultureInfo.GetCultureInfo(tag);
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.InvariantCulture;
        }
    }
}

/// <summary>The catalog built from the resource files of the modules and the platform.</summary>
internal sealed class MessageCatalog : IMessageCatalog
{
    private readonly Dictionary<string, Dictionary<string, string>> _byCulture;
    private readonly Dictionary<string, string> _defaultCultureOfKey;

    public MessageCatalog(IEnumerable<(IReadOnlyList<ResourceFile> Files, string DefaultCulture)> modules)
    {
        _byCulture = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        _defaultCultureOfKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (files, defaultCulture) in modules)
        {
            foreach (var file in files)
            {
                if (!_byCulture.TryGetValue(file.Culture, out var messages))
                {
                    _byCulture[file.Culture] = messages = new Dictionary<string, string>(StringComparer.Ordinal);
                }

                foreach (var (key, value) in file.Messages)
                {
                    messages[key] = value;
                    _defaultCultureOfKey.TryAdd(key, defaultCulture);
                }
            }
        }

        Cultures = [.. _byCulture.Keys];
        Keys = [.. _defaultCultureOfKey.Keys];
    }

    public IReadOnlyCollection<string> Cultures { get; }

    public IReadOnlyCollection<string> Keys { get; }

    public string? Find(string culture, string key)
        => _byCulture.TryGetValue(culture, out var messages) && messages.TryGetValue(key, out var message) ? message : null;

    public string? DefaultCultureOf(string key) => _defaultCultureOfKey.GetValueOrDefault(key);
}

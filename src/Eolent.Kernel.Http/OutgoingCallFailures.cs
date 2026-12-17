using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;
using Polly.Timeout;

namespace Eolent.Kernel.Http;

/// <summary>How an outgoing call failed, as far as the caller can tell what the other side did (docs/integrations.md section 1).</summary>
public enum OutgoingCallFailureKind
{
    /// <summary>
    /// The client could not send the call: no base address, a setting of its credential or of a required header without a value, or a target address the client may not reach
    /// (<see cref="OutgoingCredentialMissingException"/>, <see cref="OutgoingAddressRefusedException"/>). Nothing was sent; an operator's setting is missing or wrong.
    /// </summary>
    NotConfigured,

    /// <summary>
    /// The circuit breaker of the client is open and rejected the call before it was sent: the other side did nothing. Try again after the break. Only a refused first attempt is this kind: when
    /// the circuit opens between the retries of a call, the call ends with the outcome of the attempt before (its <c>5xx</c> answer, returned as the response, or <see cref="NoAnswer"/>).
    /// </summary>
    CircuitOpen,

    /// <summary>
    /// No answer came: a timeout, or a connection that could not be made or was lost. The request may have left, so the other side may have done the work: read its state, or repeat only a call
    /// that carries the service's idempotency key.
    /// </summary>
    NoAnswer,

    /// <summary>
    /// The other side answered with a status that is not a success; <see cref="HttpRequestException.StatusCode"/> and <see cref="OutgoingCallException.ResponseBody"/> say what it answered. Raised by
    /// <see cref="OutgoingResponses.EnsureSuccessOrThrowAsync"/>: the typed client returns every answer to the caller, as <see cref="HttpClient"/> does.
    /// </summary>
    Refused,
}

/// <summary>
/// An outgoing call of a client of <see cref="EolentHttpClientServiceCollectionExtensions.AddEolentHttpClient{TClient, TImplementation}"/> failed. The application switches on <see cref="Kind"/>; the
/// exception of the HTTP or resilience library that caused it is the <see cref="Exception.InnerException"/>, for the log, and is not part of the contract. The caller's own cancellation is not
/// such a failure: it stays an <see cref="OperationCanceledException"/>.
/// </summary>
public class OutgoingCallException : HttpRequestException
{
    /// <summary>Creates the exception, of the kind <see cref="OutgoingCallFailureKind.NoAnswer"/>.</summary>
    public OutgoingCallException()
        : this(OutgoingCallFailureKind.NoAnswer, "An outgoing call got no answer.")
    {
    }

    /// <summary>Creates the exception with a message, of the kind <see cref="OutgoingCallFailureKind.NoAnswer"/>.</summary>
    public OutgoingCallException(string message)
        : this(OutgoingCallFailureKind.NoAnswer, message)
    {
    }

    /// <summary>Creates the exception with a message and its cause, of the kind <see cref="OutgoingCallFailureKind.NoAnswer"/>.</summary>
    public OutgoingCallException(string message, Exception innerException)
        : this(OutgoingCallFailureKind.NoAnswer, message, innerException)
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="kind">How the call failed.</param>
    /// <param name="message">What happened, naming the client; never a credential, a query or a body.</param>
    /// <param name="innerException">The exception of the library that caused it, if any.</param>
    /// <param name="client">The name the client was registered under, or null.</param>
    /// <param name="statusCode">For <see cref="OutgoingCallFailureKind.Refused"/>, the status of the answer.</param>
    /// <param name="responseBody">For <see cref="OutgoingCallFailureKind.Refused"/>, the body of the answer (its start, at most <see cref="OutgoingResponses.MaxBodyLength"/> characters).</param>
    public OutgoingCallException(OutgoingCallFailureKind kind, string message, Exception? innerException = null, string? client = null, HttpStatusCode? statusCode = null, string? responseBody = null)
        : base(ErrorOf(innerException), message, innerException, statusCode)
    {
        Kind = kind;
        Client = client ?? string.Empty;
        ResponseBody = responseBody;
    }

    /// <summary>How the call failed.</summary>
    public OutgoingCallFailureKind Kind { get; }

    /// <summary>The name the client was registered under; empty when it is not known.</summary>
    public string Client { get; }

    /// <summary>For <see cref="OutgoingCallFailureKind.Refused"/>, the start of the body of the answer (at most <see cref="OutgoingResponses.MaxBodyLength"/> characters); otherwise null. It may hold personal data: do not log it or pass it to a browser as it is.</summary>
    public string? ResponseBody { get; }

    private static HttpRequestError ErrorOf(Exception? cause) => cause is HttpRequestException http ? http.HttpRequestError : HttpRequestError.Unknown;
}

/// <summary>Turns an answer that is not a success into <see cref="OutgoingCallFailureKind.Refused"/>.</summary>
public static class OutgoingResponses
{
    /// <summary>The most characters of a refused answer's body that <see cref="OutgoingCallException.ResponseBody"/> keeps.</summary>
    public const int MaxBodyLength = 16 * 1024;

    /// <summary>
    /// Returns <paramref name="response"/> when its status is a success (<c>2xx</c>); otherwise throws <see cref="OutgoingCallException"/> of the kind <see cref="OutgoingCallFailureKind.Refused"/> with
    /// the status and the start of the body. Use it in place of <see cref="HttpResponseMessage.EnsureSuccessStatusCode"/>, so a refusal is one of the four kinds. A redirect (<c>3xx</c>, which the
    /// clients never follow) is a refusal too. The caller still disposes the response.
    /// </summary>
    /// <exception cref="OutgoingCallException">The status is not a success.</exception>
    public static async Task<HttpResponseMessage> EnsureSuccessOrThrowAsync(this HttpResponseMessage response, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        var request = response.RequestMessage;
        var client = request is not null && request.Options.TryGetValue(EolentHttpRequests.Client, out var name) ? name : null;
        var body = await ReadStartAsync(response.Content, cancellationToken).ConfigureAwait(false);
        var path = request?.RequestUri is { IsAbsoluteUri: true } uri ? uri.AbsolutePath : request?.RequestUri?.OriginalString.Split('?')[0];
        var call = request is null ? "The call" : $"{request.Method.Method} {path}";
        var who = client is null ? string.Empty : $" of the client \"{client}\"";
        throw new OutgoingCallException(
            OutgoingCallFailureKind.Refused,
            $"{call}{who} was answered {(int)response.StatusCode} {response.ReasonPhrase}: the other side refused it.",
            null,
            client,
            response.StatusCode,
            body);
    }

    // The start of the body, in the charset of the answer (UTF-8 when it names none or one that is unknown). A body that cannot be read is null: the status is what the caller needs most.
    private static async Task<string?> ReadStartAsync(HttpContent? content, CancellationToken cancellationToken)
    {
        if (content is null)
        {
            return null;
        }

        try
        {
            var encoding = Encoding.UTF8;
            if (content.Headers.ContentType?.CharSet is { Length: > 0 } charset)
            {
                try
                {
                    encoding = Encoding.GetEncoding(charset.Trim('"'));
                }
                catch (ArgumentException)
                {
                }
            }

            var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true);
                var buffer = new char[MaxBodyLength];
                var read = 0;
                while (read < buffer.Length)
                {
                    var count = await reader.ReadAsync(buffer.AsMemory(read), cancellationToken).ConfigureAwait(false);
                    if (count == 0)
                    {
                        break;
                    }

                    read += count;
                }

                return new string(buffer, 0, read);
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}

/// <summary>
/// The outermost handler of every typed client: it names the client on the request (for <see cref="OutgoingResponses.EnsureSuccessOrThrowAsync"/>) and refuses a relative path on a client with no
/// base address. It maps nothing: what the handlers inside it throw (a settings store that is down, a bug) reaches the caller unchanged, and the failures of the connection and the resilience
/// pipeline are mapped by <see cref="ConnectionFailureHandler"/>.
/// </summary>
internal sealed class OutgoingFailureHandler(string client, bool hasBaseAddress) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Options.Set(EolentHttpRequests.Client, client);
        if (!hasBaseAddress && request.RequestUri is { IsAbsoluteUri: true } target && target.Host == EolentHttpClientServiceCollectionExtensions.Placeholder.Host)
        {
            throw new OutgoingCallException(OutgoingCallFailureKind.NotConfigured, $"The client \"{client}\" has no base address, and the request names a relative path; the call was not sent.", null, client);
        }

        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>
/// The handler just outside the resilience pipeline: what the pipeline and the connection inside it throw becomes <see cref="OutgoingCallException"/> of one kind, with the library's exception
/// inside. Only the pipeline (its timeouts and its circuit), the handlers the application adds after the client's registration, and the connection run inside it; the handlers that read settings
/// (the base address, the credentials) run outside it, so a failure of the settings store is never taken for a call without an answer. The caller's cancellation passes as it is.
/// </summary>
internal sealed class ConnectionFailureHandler(string client) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OutgoingCallException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (BrokenCircuitException exception)
        {
            // Only a refused first attempt sent nothing. A later one ends the call with the attempt before it, which reached the service: its answer, or the failure that left it without one.
            switch (PreviousAttempt.Take(request))
            {
                case HttpResponseMessage answer:
                    return answer;
                case Exception lost:
                    throw NoAnswer(lost);
                default:
                    throw new OutgoingCallException(OutgoingCallFailureKind.CircuitOpen, $"The circuit of the client \"{client}\" is open after repeated failures; the call was not sent.", exception, client);
            }
        }
        catch (HttpRequestException exception) when (exception.InnerException is OutgoingAddressRefusedException refused)
        {
            // Refused by the guard at connection time: nothing was sent.
            throw new OutgoingAddressRefusedException(refused.Message, exception, client);
        }
        catch (Exception exception) when (IsNoAnswer(exception))
        {
            throw NoAnswer(exception);
        }
        finally
        {
            PreviousAttempt.Discard(request);
        }
    }

    private static bool IsNoAnswer(Exception exception) => exception is TimeoutRejectedException or HttpRequestException or OperationCanceledException or IOException;

    private OutgoingCallException NoAnswer(Exception exception)
    {
        var what = exception is TimeoutRejectedException or OperationCanceledException ? "timed out" : "lost its connection or could not make one";
        return new OutgoingCallException(OutgoingCallFailureKind.NoAnswer, $"The call of the client \"{client}\" {what}; the other side may have done the work.", exception, client);
    }
}

/// <summary>
/// The outcome of the attempt before the next one of a retried call, kept on the request until the call ends: when the circuit refuses the next attempt, <see cref="ConnectionFailureHandler"/>
/// ends the call with it (the last answer, or <see cref="OutgoingCallFailureKind.NoAnswer"/>), since that attempt reached the service and CircuitOpen says nothing was sent.
/// </summary>
internal static class PreviousAttempt
{
    /// <summary>The most of a kept answer's body that is held in memory; a longer body is cut there and keeps the service's own <c>Content-Length</c> (larger than what was kept, so a reader sees it is incomplete) or has none.</summary>
    internal const int MaxKeptBody = 1024 * 1024;

    private static readonly HttpRequestOptionsKey<object> Key = new("Eolent.PreviousAttempt");

    /// <summary>
    /// The retry's <c>OnRetry</c>, which runs before the retry disposes the outcome and waits: an answer is kept as a copy in memory (its status, headers and at most <see cref="MaxKeptBody"/>
    /// bytes of its body) and the original disposed, so its connection is released before the wait; a connection lost while the body is read, or a body that does not arrive within <paramref name="readTimeout"/> (the attempt timeout), leaves the attempt without an
    /// answer, and that failure is kept. A failure is kept as its exception. What was kept for an earlier attempt is disposed.
    /// </summary>
    public static async ValueTask Keep(OnRetryArguments<HttpResponseMessage> args, TimeSpan readTimeout)
    {
        if (args.Context.GetRequestMessage() is not { } request)
        {
            return;
        }

        Discard(request);
        object? kept = args.Outcome.Exception;
        if (args.Outcome.Result is { } response)
        {
            using (response)
            {
                // The attempt's own timeout ended with its head, so the body's read has a bound of its own: the attempt timeout again.
                using var read = CancellationTokenSource.CreateLinkedTokenSource(args.Context.CancellationToken);
                read.CancelAfter(readTimeout);
                try
                {
                    kept = await BufferAsync(response, read.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is HttpRequestException or IOException)
                {
                    kept = exception;
                }
                catch (OperationCanceledException exception) when (!args.Context.CancellationToken.IsCancellationRequested)
                {
                    kept = new HttpRequestException($"The body of the answer did not arrive within {readTimeout.TotalSeconds:0.###} s.", exception);
                }
            }
        }

        if (kept is not null)
        {
            request.Options.Set(Key, kept);
        }
    }

    /// <summary>The kept outcome, which the caller now owns; null when nothing is kept.</summary>
    public static object? Take(HttpRequestMessage request)
    {
        if (!request.Options.TryGetValue(Key, out var kept))
        {
            return null;
        }

        ((IDictionary<string, object?>)request.Options).Remove(Key.Key);
        return kept;
    }

    /// <summary>Disposes a kept answer that the call did not return.</summary>
    public static void Discard(HttpRequestMessage request) => (Take(request) as IDisposable)?.Dispose();

    private static async Task<HttpResponseMessage> BufferAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using var body = new MemoryStream();
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var buffer = new byte[16 * 1024];
            int read;
            // One byte past the limit tells a cut body from one of exactly the limit.
            while (body.Length <= MaxKeptBody && (read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, MaxKeptBody + 1 - body.Length)), cancellationToken).ConfigureAwait(false)) > 0)
            {
                body.Write(buffer, 0, read);
            }
        }

        var cut = body.Length > MaxKeptBody;
        var bytes = body.GetBuffer().AsSpan(0, (int)Math.Min(body.Length, MaxKeptBody)).ToArray();
        var length = cut ? response.Content.Headers.ContentLength : bytes.Length;
        var content = new KeptContent(bytes, length);
        foreach (var header in response.Content.Headers)
        {
            if (!header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        // Set, not computed: a buffered copy would otherwise report the kept bytes' count.
        content.Headers.ContentLength = length;

        var copy = new HttpResponseMessage(response.StatusCode)
        {
            ReasonPhrase = response.ReasonPhrase,
            Version = response.Version,
            RequestMessage = response.RequestMessage,
            Content = content,
        };
        foreach (var header in response.Headers)
        {
            copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        foreach (var header in response.TrailingHeaders)
        {
            copy.TrailingHeaders.TryAddWithoutValidation(header.Key, header.Value);
        }

        return copy;
    }

    /// <summary>The kept body, whose length is <paramref name="declared"/>: the service's own for a cut body (none when it declared none), the bytes' count otherwise.</summary>
    private sealed class KeptContent(byte[] bytes, long? declared) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new MemoryStream(bytes, writable: false));

        protected override bool TryComputeLength(out long length)
        {
            length = declared ?? 0;
            return declared is not null;
        }
    }
}

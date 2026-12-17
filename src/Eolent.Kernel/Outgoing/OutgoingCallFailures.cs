using System;
using System.Net;
using System.Net.Http;

namespace Eolent.Kernel.Outgoing;

/// <summary>How an outgoing call failed, as far as the caller can tell what the other side did (docs/integrations.md section 1).</summary>
public enum OutgoingCallFailureKind
{
    /// <summary>
    /// The client could not send the call: no base address, a setting of its credential or of a required header without a value, or a target address the client may not reach
    /// (<c>OutgoingCredentialMissingException</c>, <c>OutgoingAddressRefusedException</c> of <c>Eolent.Kernel.Http</c>). Nothing was sent; an operator's setting is missing or wrong.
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
    /// <c>OutgoingResponses.EnsureSuccessOrThrowAsync</c> of <c>Eolent.Kernel.Http</c>: the typed client returns every answer to the caller, as <see cref="HttpClient"/> does.
    /// </summary>
    Refused,
}

/// <summary>
/// An outgoing call of a client of <c>AddEolentHttpClient</c> (<c>Eolent.Kernel.Http</c>) failed. The application switches on <see cref="Kind"/>; the
/// exception of the HTTP or resilience library that caused it is the <see cref="Exception.InnerException"/>, for the log, and is not part of the contract. The caller's own cancellation is not
/// such a failure: it stays an <see cref="OperationCanceledException"/>. The type lives in the core kernel, so a use case in the Application layer, which does not reference
/// <c>Eolent.Kernel.Http</c>, can catch it and decide on <see cref="Kind"/> (docs/integrations.md).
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
    /// <param name="responseBody">For <see cref="OutgoingCallFailureKind.Refused"/>, the body of the answer (its start, at most <c>OutgoingResponses.MaxBodyLength</c> characters).</param>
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

    /// <summary>For <see cref="OutgoingCallFailureKind.Refused"/>, the start of the body of the answer (at most <c>OutgoingResponses.MaxBodyLength</c> characters); otherwise null. It may hold personal data: do not log it or pass it to a browser as it is.</summary>
    public string? ResponseBody { get; }

    private static HttpRequestError ErrorOf(Exception? cause) => cause is HttpRequestException http ? http.HttpRequestError : HttpRequestError.Unknown;
}

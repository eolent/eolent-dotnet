namespace Eolent.Mail.Domain;

/// <summary>Where a queued message is (spec/mail.md sections 3 and 4).</summary>
public enum MailStatus
{
    /// <summary>Waiting for its first or next attempt.</summary>
    Pending,

    /// <summary>An instance holds it for an attempt.</summary>
    Sending,

    /// <summary>The relay accepted it.</summary>
    Sent,

    /// <summary>It ended without being sent.</summary>
    Failed,
}

/// <summary>The closed list of reasons a message ends as failed (spec/mail.md section 5). A reason names a class of failure and never an address.</summary>
public static class MailFailure
{
    /// <summary>The relay could not be reached, timed out, refused the login or answered a temporary error, and the attempts ran out.</summary>
    public const string RelayUnavailable = "relay-unavailable";

    /// <summary>The relay answered a permanent error to the message or to a recipient.</summary>
    public const string Rejected = "rejected";

    /// <summary>No relay or no sender address is set.</summary>
    public const string NotConfigured = "not-configured";

    /// <summary>The relay's address is refused by the outgoing-address check.</summary>
    public const string RefusedAddress = "refused-address";

    /// <summary>The relay does not offer STARTTLS, or the security setting is not allowed in this environment.</summary>
    public const string TlsRequired = "tls-required";
}

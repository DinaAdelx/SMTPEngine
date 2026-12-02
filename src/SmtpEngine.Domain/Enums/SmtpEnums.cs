namespace SmtpEngine.Domain.Enums;

public enum TlsMode
{
    None = 0,
    StartTls = 1,
    ImplicitTls = 2
}

public enum SmtpAuthMechanism
{
    None = 0,
    Plain = 1,
    Login = 2
}

public enum RecipientType
{
    To = 0,
    Cc = 1,
    Bcc = 2
}

public enum EmailDeliveryStatus
{
    Queued = 0,
    Processing = 1,
    /// <summary>
    /// The remote SMTP server returned 250 OK for the DATA command.
    /// Note: SMTP acceptance does not guarantee final inbox delivery.
    /// </summary>
    AcceptedByServer = 2,
    Rejected = 3,
    Failed = 4,
    /// <summary>
    /// Connection was lost after DATA payload was transmitted before receiving the final 250/4xx/5xx response.
    /// </summary>
    UnknownOutcome = 5,
    DeadLettered = 6,
    PartiallyAccepted = 7
}

public enum QueueItemStatus
{
    Pending = 0,
    Processing = 1,
    Completed = 2,
    RetryScheduled = 3,
    DeadLettered = 4,
    Cancelled = 5
}

public enum SmtpErrorCategory
{
    None = 0,
    Transient = 1,
    Permanent = 2,
    Authentication = 3,
    Configuration = 4,
    Network = 5,
    UnknownOutcome = 6
}

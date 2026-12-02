using SmtpEngine.Domain.Enums;

namespace SmtpEngine.Domain.Entities;

public class EmailMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? OwnerUserId { get; set; }
    public string? IdempotencyKey { get; set; }
    public Guid? SmtpConfigurationId { get; set; }
    public string FromAddress { get; set; } = string.Empty;
    public string? FromDisplayName { get; set; }
    public string Subject { get; set; } = string.Empty;
    public string? TextBody { get; set; }
    public string? HtmlBody { get; set; }
    public string? CustomHeadersJson { get; set; }
    public EmailDeliveryStatus Status { get; set; } = EmailDeliveryStatus.Queued;
    public int? LastSmtpResponseCode { get; set; }
    public string? LastSmtpResponseMessage { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? AcceptedAtUtc { get; set; }

    public ICollection<EmailRecipient> Recipients { get; set; } = new List<EmailRecipient>();
    public ICollection<EmailAttachment> Attachments { get; set; } = new List<EmailAttachment>();
    public ICollection<EmailDeliveryAttempt> DeliveryAttempts { get; set; } = new List<EmailDeliveryAttempt>();
}

public class EmailRecipient
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EmailMessageId { get; set; }
    public string Address { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public RecipientType Type { get; set; } = RecipientType.To;
    public EmailDeliveryStatus DeliveryOutcome { get; set; } = EmailDeliveryStatus.Queued;
    public int? SmtpResponseCode { get; set; }
    public string? SmtpResponseMessage { get; set; }
    public DateTime? LastAttemptAtUtc { get; set; }

    public EmailMessage? EmailMessage { get; set; }
}

public class EmailAttachment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EmailMessageId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = "application/octet-stream";
    public byte[] Content { get; set; } = Array.Empty<byte>();
    public long SizeBytes { get; set; }
    public bool IsInline { get; set; }
    public string? ContentId { get; set; }

    public EmailMessage? EmailMessage { get; set; }
}

using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using SmtpEngine.Domain.Entities;

namespace SmtpEngine.Application.Validation;

public sealed partial class EmailSecurityValidator
{
    private static readonly HashSet<string> BlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".com", ".scr", ".pif", ".vbs", ".js", ".msi"
    };

    [GeneratedRegex(@"^[^@\s\r\n<>]+@[^@\s\r\n<>]+\.[^@\s\r\n<>]+$")]
    private static partial Regex SimpleEmailRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9!#$&^_.+-]+/[a-zA-Z0-9!#$&^_.+-]+$")]
    private static partial Regex MimeTypeRegex();

    public long MaxAttachmentBytes { get; set; } = 10 * 1024 * 1024; // 10 MB per attachment
    public long MaxTotalAttachmentsBytes { get; set; } = 20 * 1024 * 1024; // 20 MB total
    public int MaxAttachmentsPerMessage { get; set; } = 10;
    public int MaxRecipientsPerMessage { get; set; } = 100;
    public int MaxBodyCharacters { get; set; } = 1_048_576; // 1 MB text/html
    public int MaxBulkBatchSize { get; set; } = 100;

    public void ValidateEmailMessage(EmailMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.FromAddress) || !IsValidEmail(message.FromAddress))
            throw new ArgumentException($"Invalid sender email address: '{message.FromAddress}'.");

        ValidateNoCrlf(message.FromAddress, nameof(message.FromAddress));
        ValidateNoCrlf(message.FromDisplayName, nameof(message.FromDisplayName));
        ValidateNoCrlf(message.Subject, nameof(message.Subject));

        if (message.Recipients == null || message.Recipients.Count == 0)
            throw new ArgumentException("At least one recipient (To, Cc, or Bcc) is required.");

        if (message.Recipients.Count > MaxRecipientsPerMessage)
            throw new ArgumentException($"Recipient count ({message.Recipients.Count}) exceeds maximum allowed ({MaxRecipientsPerMessage}).");

        foreach (var recipient in message.Recipients)
        {
            if (string.IsNullOrWhiteSpace(recipient.Address) || !IsValidEmail(recipient.Address))
                throw new ArgumentException($"Invalid recipient email address: '{recipient.Address}'.");

            ValidateNoCrlf(recipient.Address, nameof(EmailRecipient.Address));
            ValidateNoCrlf(recipient.DisplayName, nameof(EmailRecipient.DisplayName));
        }

        if (string.IsNullOrEmpty(message.TextBody) && string.IsNullOrEmpty(message.HtmlBody))
            throw new ArgumentException("Email message must have either TextBody or HtmlBody.");

        if (message.TextBody?.Length > MaxBodyCharacters)
            throw new ArgumentException($"TextBody exceeds maximum allowed length ({MaxBodyCharacters} characters).");
        if (message.HtmlBody?.Length > MaxBodyCharacters)
            throw new ArgumentException($"HtmlBody exceeds maximum allowed length ({MaxBodyCharacters} characters).");

        if (message.Attachments.Count > MaxAttachmentsPerMessage)
            throw new ArgumentException($"Attachment count ({message.Attachments.Count}) exceeds maximum allowed ({MaxAttachmentsPerMessage}).");

        long totalAttachmentBytes = 0;
        foreach (var att in message.Attachments)
        {
            if (string.IsNullOrWhiteSpace(att.FileName))
                throw new ArgumentException("Attachment filename cannot be empty.");

            ValidateNoCrlf(att.FileName, nameof(EmailAttachment.FileName));
            ValidateSafeFileName(att.FileName);
            ValidateNoCrlf(att.ContentType, nameof(EmailAttachment.ContentType));

            if (!MimeTypeRegex().IsMatch(att.ContentType))
                throw new ArgumentException($"Invalid attachment ContentType '{att.ContentType}'.");

            var ext = Path.GetExtension(att.FileName);
            if (!string.IsNullOrEmpty(ext) && BlockedExtensions.Contains(ext))
                throw new ArgumentException($"Attachment extension '{ext}' is blocked by security policy.");

            if (att.Content.Length > MaxAttachmentBytes)
                throw new ArgumentException($"Attachment '{att.FileName}' exceeds maximum allowed size ({MaxAttachmentBytes} bytes).");

            totalAttachmentBytes += att.Content.Length;
            if (totalAttachmentBytes > MaxTotalAttachmentsBytes)
                throw new ArgumentException($"Total attachment size exceeds maximum allowed ({MaxTotalAttachmentsBytes} bytes).");
        }
    }

    public static void ValidateSafeFileName(string fileName)
    {
        if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains("..") || fileName.Contains(':'))
            throw new ArgumentException($"Unsafe attachment filename '{fileName}': path characters are not permitted.");
    }

    public static bool IsValidEmail(string address) => SimpleEmailRegex().IsMatch(address);

    public static void ValidateNoCrlf(string? value, string fieldName)
    {
        if (value == null) return;
        if (value.Contains('\r') || value.Contains('\n') || value.Contains('\0'))
            throw new ArgumentException($"Potential header/CRLF injection detected in '{fieldName}'.", fieldName);
    }
}

public interface IRateLimiter
{
    Task EnsureWithinLimitAsync(Guid configurationId, CancellationToken ct = default);
}

public sealed class SlidingWindowRateLimiter : IRateLimiter
{
    private readonly ConcurrentDictionary<Guid, Queue<DateTime>> _windows = new();
    private readonly int _maxRequestsPerMinute;

    public SlidingWindowRateLimiter(int maxRequestsPerMinute = 1000)
    {
        _maxRequestsPerMinute = maxRequestsPerMinute;
    }

    public Task EnsureWithinLimitAsync(Guid configurationId, CancellationToken ct = default)
    {
        EnsureWithinLimit(configurationId);
        return Task.CompletedTask;
    }

    public void EnsureWithinLimit(Guid configurationId)
    {
        var queue = _windows.GetOrAdd(configurationId, _ => new Queue<DateTime>());
        var now = DateTime.UtcNow;
        var cutoff = now.AddMinutes(-1);

        lock (queue)
        {
            while (queue.Count > 0 && queue.Peek() < cutoff)
                queue.Dequeue();

            if (queue.Count >= _maxRequestsPerMinute)
                throw new InvalidOperationException($"Rate limit exceeded ({_maxRequestsPerMinute} emails/min) for configuration {configurationId}.");

            queue.Enqueue(now);
        }
    }
}

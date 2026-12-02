using SmtpEngine.Domain.Enums;

namespace SmtpEngine.API.Contracts;

public record RecipientDto(string Address, string? DisplayName = null, RecipientType Type = RecipientType.To);

public record AttachmentDto(string FileName, string ContentType, string Base64Content, bool IsInline = false, string? ContentId = null);

public record SendEmailRequest(
    string? FromAddress,
    string? FromDisplayName,
    string Subject,
    string? TextBody,
    string? HtmlBody,
    List<RecipientDto> Recipients,
    List<AttachmentDto>? Attachments = null,
    Dictionary<string, string>? CustomHeaders = null,
    Guid? SmtpConfigurationId = null,
    string? IdempotencyKey = null,
    bool QueueForBackground = false);

public record SendBulkRequest(List<SendEmailRequest> Messages, bool QueueForBackground = true);

public record DeliveryAttemptDto(
    Guid Id,
    int AttemptNumber,
    DateTime StartedAtUtc,
    DateTime? CompletedAtUtc,
    long DurationMs,
    EmailDeliveryStatus Outcome,
    SmtpErrorCategory ErrorCategory,
    int? SmtpResponseCode,
    string? SmtpResponseMessage,
    string? ErrorMessage);

public record EmailStatusResponse(
    Guid Id,
    string? IdempotencyKey,
    Guid? SmtpConfigurationId,
    string FromAddress,
    string Subject,
    EmailDeliveryStatus Status,
    int? LastSmtpResponseCode,
    string? LastSmtpResponseMessage,
    DateTime CreatedAtUtc,
    DateTime? AcceptedAtUtc,
    List<DeliveryAttemptDto> Attempts);

public record CreateSmtpConfigRequest(
    string Name,
    string Host,
    int Port,
    string? Username,
    string? Password,
    TlsMode TlsMode,
    SmtpAuthMechanism AuthMechanism,
    int ConnectionTimeoutMs,
    int CommandTimeoutMs,
    string SenderAddress,
    string? SenderDisplayName,
    long MaxMessageSizeBytes,
    int MaxConcurrentConnections,
    bool IsEnabled,
    bool IsDefault);

public record SmtpConfigResponse(
    Guid Id,
    string Name,
    string Host,
    int Port,
    string? Username,
    bool HasPassword,
    TlsMode TlsMode,
    SmtpAuthMechanism AuthMechanism,
    int ConnectionTimeoutMs,
    int CommandTimeoutMs,
    string SenderAddress,
    string? SenderDisplayName,
    long MaxMessageSizeBytes,
    int MaxConcurrentConnections,
    bool IsEnabled,
    bool IsDefault,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc);

public record ConfigurationHealthDto(
    Guid ConfigurationId,
    string Name,
    string Host,
    bool IsEnabled,
    int TotalAttempts,
    int AcceptedCount,
    int FailedCount,
    double AverageDurationMs);

public record MonitoringSummaryResponse(
    int TotalQueued,
    int AcceptedByServer,
    int Failed,
    int Rejected,
    int UnknownOutcome,
    int PendingRetries,
    int DeadLettered,
    double AverageSmtpProcessingTimeMs,
    int TotalDeliveryAttempts,
    int ConnectionFailures,
    Dictionary<int, int> SmtpResponseCodes,
    List<ConfigurationHealthDto> ConfigurationHealth);

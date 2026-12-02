using SmtpEngine.Domain.Enums;

namespace SmtpEngine.Domain.Models;

public record SmtpResponse(
    int Code,
    IReadOnlyList<string> Lines,
    string RawText,
    string? EnhancedStatusCode = null)
{
    public bool IsPositivePreliminary => Code is >= 100 and < 200;
    public bool IsPositiveCompletion => Code is >= 200 and < 300;
    public bool IsPositiveIntermediate => Code is >= 300 and < 400;
    public bool IsTransientNegative => Code is >= 400 and < 500;
    public bool IsPermanentNegative => Code is >= 500 and < 600;
    public bool IsSuccess => IsPositiveCompletion || IsPositiveIntermediate;
}

public class SmtpCapabilities
{
    public bool SupportsStartTls { get; set; }
    public bool SupportsAuthPlain { get; set; }
    public bool SupportsAuthLogin { get; set; }
    public long? MaxSizeBytes { get; set; }
    public bool SupportsPipelining { get; set; }
    public bool Supports8BitMime { get; set; }
    public bool SupportsSmtpUtf8 { get; set; }
    public List<string> RawExtensions { get; set; } = new();
}

public record RecipientDeliveryResult(
    string Address,
    bool Accepted,
    int? ResponseCode,
    string? ResponseMessage,
    SmtpErrorCategory ErrorCategory);

public class SmtpDeliveryResult
{
    public EmailDeliveryStatus Outcome { get; set; }
    public SmtpErrorCategory ErrorCategory { get; set; } = SmtpErrorCategory.None;
    public int? ResponseCode { get; set; }
    public string? ResponseMessage { get; set; }
    public long DurationMs { get; set; }
    public string? ErrorMessage { get; set; }
    public string ProtocolTranscript { get; set; } = string.Empty;
    public List<RecipientDeliveryResult> RecipientResults { get; set; } = new();
}

public class SmtpValidationResult
{
    public bool IsValid { get; set; }
    public string Message { get; set; } = string.Empty;
    public SmtpCapabilities? Capabilities { get; set; }
    public string ProtocolTranscript { get; set; } = string.Empty;
}

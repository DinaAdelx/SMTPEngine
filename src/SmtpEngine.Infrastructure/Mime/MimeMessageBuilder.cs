using System.Text;
using System.Text.Json;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Interfaces;

namespace SmtpEngine.Infrastructure.Mime;

public sealed class MimeMessageBuilder : IMimeMessageBuilder
{
    public byte[] BuildMimeMessage(EmailMessage message)
    {
        ValidateNoCrlf(message.FromAddress, nameof(message.FromAddress));
        ValidateNoCrlf(message.FromDisplayName, nameof(message.FromDisplayName));
        ValidateNoCrlf(message.Subject, nameof(message.Subject));

        var sb = new StringBuilder(1024);

        // Standard RFC 5322 Headers
        sb.Append("Date: ").Append(DateTimeOffset.UtcNow.ToString("ddd, dd MMM yyyy HH:mm:ss +0000", System.Globalization.CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("Message-ID: <").Append(message.Id.ToString("N")).Append('@').Append(ExtractDomain(message.FromAddress)).Append(">\r\n");
        sb.Append("From: ").Append(FormatAddress(message.FromAddress, message.FromDisplayName)).Append("\r\n");

        AppendRecipientsHeader(sb, "To", message.Recipients.Where(r => r.Type == RecipientType.To));
        AppendRecipientsHeader(sb, "Cc", message.Recipients.Where(r => r.Type == RecipientType.Cc));
        // BCC recipients are intentionally omitted from MIME headers (envelope-only).

        sb.Append("Subject: ").Append(EncodeHeaderValue(message.Subject)).Append("\r\n");
        sb.Append("MIME-Version: 1.0\r\n");

        // Custom headers with CRLF injection protection
        if (!string.IsNullOrWhiteSpace(message.CustomHeadersJson))
        {
            var customHeaders = JsonSerializer.Deserialize<Dictionary<string, string>>(message.CustomHeadersJson);
            if (customHeaders != null)
            {
                foreach (var (key, value) in customHeaders)
                {
                    ValidateNoCrlf(key, $"CustomHeaderKey:{key}");
                    ValidateNoCrlf(value, $"CustomHeaderValue:{key}");
                    if (key.Contains(':'))
                        throw new ArgumentException($"Invalid header name '{key}': contains colon.");

                    sb.Append(key).Append(": ").Append(EncodeHeaderValue(value)).Append("\r\n");
                }
            }
        }

        var inlineAttachments = message.Attachments.Where(a => a.IsInline).ToList();
        var regularAttachments = message.Attachments.Where(a => !a.IsInline).ToList();

        bool hasRegularAttachments = regularAttachments.Count > 0;
        bool hasInline = inlineAttachments.Count > 0;

        if (hasRegularAttachments)
        {
            var mixedBoundary = $"----=_Mixed_{Guid.NewGuid():N}";
            sb.Append($"Content-Type: multipart/mixed; boundary=\"{mixedBoundary}\"\r\n\r\n");
            sb.Append($"--{mixedBoundary}\r\n");

            AppendBodyOrRelated(sb, message, inlineAttachments, hasInline);

            foreach (var att in regularAttachments)
            {
                sb.Append($"\r\n--{mixedBoundary}\r\n");
                AppendAttachmentPart(sb, att, isInline: false);
            }

            sb.Append($"\r\n--{mixedBoundary}--\r\n");
        }
        else
        {
            AppendBodyOrRelated(sb, message, inlineAttachments, hasInline);
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static void AppendBodyOrRelated(
        StringBuilder sb,
        EmailMessage message,
        List<EmailAttachment> inlineAttachments,
        bool hasInline)
    {
        if (hasInline)
        {
            var relatedBoundary = $"----=_Related_{Guid.NewGuid():N}";
            sb.Append($"Content-Type: multipart/related; boundary=\"{relatedBoundary}\"\r\n\r\n");
            sb.Append($"--{relatedBoundary}\r\n");

            AppendAlternativeOrSingleBody(sb, message);

            foreach (var inline in inlineAttachments)
            {
                sb.Append($"\r\n--{relatedBoundary}\r\n");
                AppendAttachmentPart(sb, inline, isInline: true);
            }

            sb.Append($"\r\n--{relatedBoundary}--\r\n");
        }
        else
        {
            AppendAlternativeOrSingleBody(sb, message);
        }
    }

    private static void AppendAlternativeOrSingleBody(StringBuilder sb, EmailMessage message)
    {
        bool hasText = !string.IsNullOrEmpty(message.TextBody);
        bool hasHtml = !string.IsNullOrEmpty(message.HtmlBody);

        if (hasText && hasHtml)
        {
            var altBoundary = $"----=_Alt_{Guid.NewGuid():N}";
            sb.Append($"Content-Type: multipart/alternative; boundary=\"{altBoundary}\"\r\n\r\n");

            sb.Append($"--{altBoundary}\r\n");
            AppendTextPart(sb, "text/plain", message.TextBody!);

            sb.Append($"\r\n--{altBoundary}\r\n");
            AppendTextPart(sb, "text/html", message.HtmlBody!);

            sb.Append($"\r\n--{altBoundary}--\r\n");
        }
        else if (hasHtml)
        {
            AppendTextPart(sb, "text/html", message.HtmlBody!);
        }
        else
        {
            AppendTextPart(sb, "text/plain", message.TextBody ?? string.Empty);
        }
    }

    private static void AppendTextPart(StringBuilder sb, string mediaType, string body)
    {
        sb.Append($"Content-Type: {mediaType}; charset=\"utf-8\"\r\n");
        sb.Append("Content-Transfer-Encoding: base64\r\n\r\n");
        var bytes = Encoding.UTF8.GetBytes(body);
        sb.Append(Convert.ToBase64String(bytes, Base64FormattingOptions.InsertLineBreaks));
        sb.Append("\r\n");
    }

    private static void AppendAttachmentPart(StringBuilder sb, EmailAttachment att, bool isInline)
    {
        ValidateNoCrlf(att.FileName, nameof(att.FileName));
        ValidateNoCrlf(att.ContentType, nameof(att.ContentType));

        var encodedFileName = EncodeHeaderValue(att.FileName);
        sb.Append($"Content-Type: {att.ContentType}; name=\"{encodedFileName}\"\r\n");
        sb.Append("Content-Transfer-Encoding: base64\r\n");

        if (isInline)
        {
            var cid = string.IsNullOrWhiteSpace(att.ContentId) ? att.Id.ToString("N") : att.ContentId;
            ValidateNoCrlf(cid, nameof(att.ContentId));
            sb.Append($"Content-ID: <{cid}>\r\n");
            sb.Append($"Content-Disposition: inline; filename=\"{encodedFileName}\"\r\n\r\n");
        }
        else
        {
            sb.Append($"Content-Disposition: attachment; filename=\"{encodedFileName}\"\r\n\r\n");
        }

        sb.Append(Convert.ToBase64String(att.Content, Base64FormattingOptions.InsertLineBreaks));
        sb.Append("\r\n");
    }

    private static void AppendRecipientsHeader(StringBuilder sb, string headerName, IEnumerable<EmailRecipient> recipients)
    {
        var list = recipients.ToList();
        if (list.Count == 0) return;

        sb.Append(headerName).Append(": ");
        for (int i = 0; i < list.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            ValidateNoCrlf(list[i].Address, nameof(EmailRecipient.Address));
            ValidateNoCrlf(list[i].DisplayName, nameof(EmailRecipient.DisplayName));
            sb.Append(FormatAddress(list[i].Address, list[i].DisplayName));
        }
        sb.Append("\r\n");
    }

    private static string FormatAddress(string address, string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
            return $"<{address}>";

        return $"{EncodeHeaderValue(displayName)} <{address}>";
    }

    /// <summary>
    /// Encodes non-ASCII header values using RFC 2047 Base64 UTF-8 encoded-word syntax.
    /// </summary>
    public static string EncodeHeaderValue(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        bool isAscii = value.All(c => c >= 32 && c <= 126);
        if (isAscii) return value;

        var bytes = Encoding.UTF8.GetBytes(value);
        return $"=?UTF-8?B?{Convert.ToBase64String(bytes)}?=";
    }

    private static string ExtractDomain(string email)
    {
        var at = email.IndexOf('@');
        return at >= 0 && at < email.Length - 1 ? email[(at + 1)..] : "localhost";
    }

    public static void ValidateNoCrlf(string? value, string fieldName)
    {
        if (value == null) return;
        if (value.Contains('\r') || value.Contains('\n') || value.Contains('\0'))
        {
            throw new ArgumentException($"Potential header/CRLF injection detected in '{fieldName}'.", fieldName);
        }
    }
}

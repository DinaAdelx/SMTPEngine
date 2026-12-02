using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Interfaces;

namespace SmtpEngine.Infrastructure.Mime;

public sealed partial class MimeMessageBuilder : IMimeMessageBuilder
{
    private static readonly HashSet<string> ProtectedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "From", "To", "Cc", "Bcc", "Subject", "Date", "Message-ID",
        "MIME-Version", "Content-Type", "Content-Transfer-Encoding"
    };

    [GeneratedRegex(@"^[!#$%&'*+\-.^_`|~0-9A-Za-z]+$")]
    private static partial Regex HeaderNameRegex();

    public byte[] BuildMimeMessage(EmailMessage message)
    {
        ValidateNoCrlf(message.FromAddress, nameof(message.FromAddress));
        ValidateNoCrlf(message.FromDisplayName, nameof(message.FromDisplayName));
        ValidateNoCrlf(message.Subject, nameof(message.Subject));

        var sb = new StringBuilder(1024);

        AppendFoldedHeader(sb, "Date", DateTimeOffset.UtcNow.ToString("ddd, dd MMM yyyy HH:mm:ss +0000", System.Globalization.CultureInfo.InvariantCulture));
        AppendFoldedHeader(sb, "Message-ID", $"<{message.Id:N}@{ExtractDomain(message.FromAddress)}>");
        AppendFoldedHeader(sb, "From", FormatAddress(message.FromAddress, message.FromDisplayName));

        AppendRecipientsHeader(sb, "To", message.Recipients.Where(r => r.Type == RecipientType.To));
        AppendRecipientsHeader(sb, "Cc", message.Recipients.Where(r => r.Type == RecipientType.Cc));
        // BCC recipients are intentionally omitted from MIME headers (envelope-only).

        AppendFoldedHeader(sb, "Subject", EncodeHeaderValue(message.Subject));
        sb.Append("MIME-Version: 1.0\r\n");

        if (!string.IsNullOrWhiteSpace(message.CustomHeadersJson))
        {
            var customHeaders = JsonSerializer.Deserialize<Dictionary<string, string>>(message.CustomHeadersJson);
            if (customHeaders != null)
            {
                foreach (var (key, value) in customHeaders)
                {
                    ValidateNoCrlf(key, $"CustomHeaderKey:{key}");
                    ValidateNoCrlf(value, $"CustomHeaderValue:{key}");
                    if (!HeaderNameRegex().IsMatch(key))
                        throw new ArgumentException($"Invalid header name '{key}'.");
                    if (ProtectedHeaders.Contains(key))
                        throw new ArgumentException($"Custom header '{key}' cannot override a protected structural header.");

                    AppendFoldedHeader(sb, key, EncodeHeaderValue(value));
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

        var disposition = isInline ? "inline" : "attachment";
        // RFC 2047 §5 forbids encoded-words inside quoted-string parameters; use ASCII fallback + RFC 2231 filename*
        var asciiFallback = EscapeQuotedString(CreateAsciiFilenameFallback(att.FileName));
        var rfc2231Name = EncodeRfc2231Parameter("name", att.FileName);
        var rfc2231Filename = EncodeRfc2231Parameter("filename", att.FileName);

        AppendFoldedHeader(sb, "Content-Type", $"{att.ContentType}; name=\"{asciiFallback}\"; {rfc2231Name}");
        sb.Append("Content-Transfer-Encoding: base64\r\n");

        if (isInline)
        {
            var cid = string.IsNullOrWhiteSpace(att.ContentId) ? att.Id.ToString("N") : att.ContentId;
            ValidateNoCrlf(cid, nameof(att.ContentId));
            sb.Append($"Content-ID: <{cid}>\r\n");
        }

        AppendFoldedHeader(sb, "Content-Disposition", $"{disposition}; filename=\"{asciiFallback}\"; {rfc2231Filename}");
        sb.Append("\r\n");
        sb.Append(Convert.ToBase64String(att.Content, Base64FormattingOptions.InsertLineBreaks));
        sb.Append("\r\n");
    }

    private static string CreateAsciiFilenameFallback(string fileName)
    {
        var sb = new StringBuilder(fileName.Length);
        foreach (char c in fileName)
        {
            sb.Append(c is >= ' ' and <= '~' ? c : '_');
        }
        return sb.Length > 0 ? sb.ToString() : "attachment";
    }

    private static void AppendRecipientsHeader(StringBuilder sb, string headerName, IEnumerable<EmailRecipient> recipients)
    {
        var list = recipients.ToList();
        if (list.Count == 0) return;

        var formatted = new List<string>(list.Count);
        foreach (var r in list)
        {
            ValidateNoCrlf(r.Address, nameof(EmailRecipient.Address));
            ValidateNoCrlf(r.DisplayName, nameof(EmailRecipient.DisplayName));
            formatted.Add(FormatAddress(r.Address, r.DisplayName));
        }

        AppendFoldedHeader(sb, headerName, string.Join(", ", formatted));
    }

    private static string FormatAddress(string address, string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
            return $"<{address}>";

        if (displayName.All(c => c >= 32 && c <= 126))
        {
            // Quote display name if it contains RFC 5322 specials
            const string specials = "()<>@,;:\\\".[]";
            if (displayName.Any(c => specials.Contains(c)))
            {
                return $"\"{EscapeQuotedString(displayName)}\" <{address}>";
            }
            return $"{displayName} <{address}>";
        }

        return $"{EncodeHeaderValue(displayName)} <{address}>";
    }

    /// <summary>
    /// Encodes non-ASCII header values using RFC 2047 Base64 UTF-8 encoded-word syntax,
    /// splitting into multiple encoded-words so each stays within the 75-character limit.
    /// </summary>
    public static string EncodeHeaderValue(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        bool isAscii = value.All(c => c >= 32 && c <= 126);
        if (isAscii) return value;

        const int maxBytesPerWord = 45; // 45 bytes -> 60 base64 chars + 12 wrapper chars = 72 <= 75
        var words = new List<string>();
        var current = new StringBuilder();
        int currentByteCount = 0;

        var enumerator = System.Globalization.StringInfo.GetTextElementEnumerator(value);
        while (enumerator.MoveNext())
        {
            var element = enumerator.GetTextElement();
            int elementBytes = Encoding.UTF8.GetByteCount(element);

            if (currentByteCount + elementBytes > maxBytesPerWord && current.Length > 0)
            {
                words.Add($"=?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(current.ToString()))}?=");
                current.Clear();
                currentByteCount = 0;
            }

            current.Append(element);
            currentByteCount += elementBytes;
        }

        if (current.Length > 0)
        {
            words.Add($"=?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(current.ToString()))}?=");
        }

        return string.Join(" ", words);
    }

    private static string EncodeRfc2231Parameter(string paramName, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var sb = new StringBuilder(bytes.Length * 3);
        sb.Append(paramName).Append("*=UTF-8''");
        foreach (byte b in bytes)
        {
            bool isAttrChar = (b >= '0' && b <= '9') || (b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z') || b is (byte)'-' or (byte)'.' or (byte)'_';
            if (isAttrChar)
                sb.Append((char)b);
            else
                sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    private static string EscapeQuotedString(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static void AppendFoldedHeader(StringBuilder sb, string name, string value)
    {
        const int maxLineLength = 78;
        var full = $"{name}: {value}";
        if (full.Length <= maxLineLength)
        {
            sb.Append(full).Append("\r\n");
            return;
        }

        int pos = 0;
        bool firstLine = true;
        while (pos < full.Length)
        {
            int remaining = full.Length - pos;
            int limit = firstLine ? maxLineLength : maxLineLength - 1;
            if (remaining <= limit)
            {
                if (!firstLine) sb.Append(' ');
                sb.Append(full.AsSpan(pos)).Append("\r\n");
                break;
            }

            // Find last space within limit; if none, find next space after limit so tokens aren't broken mid-word
            int splitAt = full.LastIndexOf(' ', pos + limit, limit);
            if (splitAt <= pos)
            {
                splitAt = full.IndexOf(' ', pos + limit);
                if (splitAt < 0)
                {
                    if (!firstLine) sb.Append(' ');
                    sb.Append(full.AsSpan(pos)).Append("\r\n");
                    break;
                }
            }

            if (!firstLine) sb.Append(' ');
            sb.Append(full.AsSpan(pos, splitAt - pos)).Append("\r\n");
            pos = splitAt + 1;
            firstLine = false;
        }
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

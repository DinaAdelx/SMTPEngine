using System.Text.RegularExpressions;
using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Exceptions;
using SmtpEngine.Domain.Interfaces;
using SmtpEngine.Domain.Models;

namespace SmtpEngine.Infrastructure.Smtp;

public sealed partial class SmtpResponseParser : ISmtpResponseParser
{
    private const int MaxResponseLines = 256;
    private const int MaxResponseChars = 65536;

    [GeneratedRegex(@"^([245]\.\d+\.\d+)\b")]
    private static partial Regex EnhancedStatusRegex();

    public async Task<SmtpResponse> ReadResponseAsync(ISmtpConnection connection, int timeoutMs, CancellationToken ct = default)
    {
        var lines = new List<string>();
        var rawLines = new List<string>();
        int? firstCode = null;
        string? enhancedCode = null;
        int totalChars = 0;

        while (true)
        {
            var line = await connection.ReadLineAsync(timeoutMs, ct);
            if (line == null)
            {
                throw new IOException("Unexpected end of stream while reading SMTP server response.");
            }

            if (lines.Count >= MaxResponseLines || (totalChars + line.Length) > MaxResponseChars)
            {
                throw new SmtpProtocolException(
                    "SMTP server response exceeded maximum allowed line or byte limit.",
                    category: SmtpErrorCategory.Permanent);
            }

            totalChars += line.Length;
            rawLines.Add(line);

            if (line.Length < 3 ||
                !char.IsDigit(line[0]) || !char.IsDigit(line[1]) || !char.IsDigit(line[2]) ||
                !int.TryParse(line.AsSpan(0, 3), out int code))
            {
                throw new SmtpProtocolException($"Malformed SMTP response line: '{line}'", category: SmtpErrorCategory.Permanent);
            }

            if (line.Length > 3 && line[3] != '-' && line[3] != ' ')
            {
                throw new SmtpProtocolException($"Malformed SMTP response separator in line: '{line}'", code, SmtpErrorCategory.Permanent);
            }

            if (firstCode.HasValue && firstCode.Value != code)
            {
                throw new SmtpProtocolException(
                    $"Mismatched SMTP multiline response code: expected {firstCode.Value}, got {code}.",
                    code,
                    SmtpErrorCategory.Permanent);
            }

            firstCode ??= code;
            var text = line.Length > 4 ? line[4..] : string.Empty;
            lines.Add(text);

            if (enhancedCode == null && !string.IsNullOrEmpty(text))
            {
                var match = EnhancedStatusRegex().Match(text);
                if (match.Success)
                    enhancedCode = match.Groups[1].Value;
            }

            bool isContinuation = line.Length >= 4 && line[3] == '-';
            if (!isContinuation)
            {
                break;
            }
        }

        return new SmtpResponse(
            firstCode!.Value,
            lines,
            string.Join("\r\n", rawLines),
            enhancedCode);
    }

    public SmtpCapabilities ParseEhloCapabilities(SmtpResponse ehloResponse)
    {
        var capabilities = new SmtpCapabilities();
        if (!ehloResponse.IsPositiveCompletion)
            return capabilities;

        for (int i = 1; i < ehloResponse.Lines.Count; i++)
        {
            var ext = ehloResponse.Lines[i].Trim();
            if (string.IsNullOrEmpty(ext)) continue;

            capabilities.RawExtensions.Add(ext);
            var upper = ext.ToUpperInvariant();

            if (upper == "STARTTLS")
            {
                capabilities.SupportsStartTls = true;
            }
            else if (upper == "PIPELINING")
            {
                capabilities.SupportsPipelining = true;
            }
            else if (upper == "8BITMIME")
            {
                capabilities.Supports8BitMime = true;
            }
            else if (upper == "SMTPUTF8")
            {
                capabilities.SupportsSmtpUtf8 = true;
            }
            else if (upper.StartsWith("AUTH ", StringComparison.Ordinal) || upper.StartsWith("AUTH=", StringComparison.Ordinal))
            {
                var mechanisms = upper[5..].Split(new[] { ' ', '=' }, StringSplitOptions.RemoveEmptyEntries);
                if (mechanisms.Contains("PLAIN")) capabilities.SupportsAuthPlain = true;
                if (mechanisms.Contains("LOGIN")) capabilities.SupportsAuthLogin = true;
            }
            else if (upper.StartsWith("SIZE ", StringComparison.Ordinal))
            {
                if (long.TryParse(upper[5..].Trim(), out var maxSize))
                    capabilities.MaxSizeBytes = maxSize;
            }
        }

        return capabilities;
    }

    public static SmtpErrorCategory ClassifyStatusCode(int code) => code switch
    {
        >= 200 and < 400 => SmtpErrorCategory.None,
        421 or 450 or 451 or 452 or (>= 400 and < 500) => SmtpErrorCategory.Transient,
        530 or 535 => SmtpErrorCategory.Authentication,
        500 or 501 or 502 or 503 or 504 or 550 or 551 or 552 or 553 or 554 or (>= 500 and < 600) => SmtpErrorCategory.Permanent,
        _ => SmtpErrorCategory.Permanent
    };
}

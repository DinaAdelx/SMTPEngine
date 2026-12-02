using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Exceptions;
using SmtpEngine.Domain.Interfaces;
using SmtpEngine.Domain.Models;

namespace SmtpEngine.Infrastructure.Smtp;

public sealed class SmtpClient : ISmtpClient
{
    private readonly ISmtpConnectionPool _connectionPool;
    private readonly ISmtpCommandExecutor _commandExecutor;
    private readonly ISmtpResponseParser _responseParser;

    public SmtpClient(
        ISmtpConnectionPool connectionPool,
        ISmtpCommandExecutor commandExecutor,
        ISmtpResponseParser responseParser)
    {
        _connectionPool = connectionPool;
        _commandExecutor = commandExecutor;
        _responseParser = responseParser;
    }

    public async Task<SmtpDeliveryResult> SendAsync(
        SmtpConfiguration config,
        string? plainPassword,
        string envelopeFrom,
        IReadOnlyList<string> envelopeRecipients,
        byte[] rawMimeMessage,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var transcript = new List<string>();
        bool dataTerminatorSent = false;

        if (rawMimeMessage.Length > config.MaxMessageSizeBytes)
        {
            return new SmtpDeliveryResult
            {
                Outcome = EmailDeliveryStatus.Rejected,
                ErrorCategory = SmtpErrorCategory.Configuration,
                ErrorMessage = $"Message size ({rawMimeMessage.Length} bytes) exceeds configured limit ({config.MaxMessageSizeBytes} bytes).",
                DurationMs = sw.ElapsedMilliseconds
            };
        }

        PooledSmtpConnection? pooled = null;
        try
        {
            pooled = await _connectionPool.AcquireAsync(config, plainPassword, ct);
            var conn = pooled.Connection;

            if (conn.Capabilities.MaxSizeBytes.HasValue && rawMimeMessage.Length > conn.Capabilities.MaxSizeBytes.Value)
            {
                return new SmtpDeliveryResult
                {
                    Outcome = EmailDeliveryStatus.Rejected,
                    ErrorCategory = SmtpErrorCategory.Permanent,
                    ResponseCode = 552,
                    ErrorMessage = $"Message size ({rawMimeMessage.Length} bytes) exceeds server SIZE limit ({conn.Capabilities.MaxSizeBytes.Value} bytes).",
                    DurationMs = sw.ElapsedMilliseconds
                };
            }

            // Check SMTPUTF8 requirement for internationalized envelope addresses (RFC 6531)
            bool requiresSmtpUtf8 = !IsAscii(envelopeFrom) || envelopeRecipients.Any(r => !IsAscii(r));
            if (requiresSmtpUtf8 && !conn.Capabilities.SupportsSmtpUtf8)
            {
                return new SmtpDeliveryResult
                {
                    Outcome = EmailDeliveryStatus.Rejected,
                    ErrorCategory = SmtpErrorCategory.Configuration,
                    ErrorMessage = "Internationalized envelope addresses require SMTPUTF8 capability, which is not advertised by the server.",
                    DurationMs = sw.ElapsedMilliseconds,
                    ProtocolTranscript = string.Join("\n", transcript)
                };
            }

            // MAIL FROM
            var mailFromCmd = requiresSmtpUtf8
                ? $"MAIL FROM:<{envelopeFrom}> SMTPUTF8"
                : $"MAIL FROM:<{envelopeFrom}>";

            var mailFromResp = await _commandExecutor.ExecuteAsync(
                conn,
                mailFromCmd,
                config.CommandTimeoutMs,
                transcript: transcript,
                ct: ct);

            if (!mailFromResp.IsPositiveCompletion)
            {
                await TryResetAsync(conn, config.CommandTimeoutMs, pooled, ct);
                return BuildFailureResult(mailFromResp, sw.ElapsedMilliseconds, transcript);
            }

            // RCPT TO (support partial acceptance)
            var recipientResults = new List<RecipientDeliveryResult>();
            foreach (var recipient in envelopeRecipients)
            {
                var rcptResp = await _commandExecutor.ExecuteAsync(
                    conn,
                    $"RCPT TO:<{recipient}>",
                    config.CommandTimeoutMs,
                    transcript: transcript,
                    ct: ct);

                var rcptMsg = string.Join(" ", rcptResp.Lines);
                if (rcptResp.IsPositiveCompletion)
                {
                    recipientResults.Add(new RecipientDeliveryResult(recipient, true, rcptResp.Code, rcptMsg, SmtpErrorCategory.None));
                }
                else
                {
                    var cat = SmtpResponseParser.ClassifyStatusCode(rcptResp.Code);
                    recipientResults.Add(new RecipientDeliveryResult(recipient, false, rcptResp.Code, rcptMsg, cat));
                }
            }

            int acceptedRcptCount = recipientResults.Count(r => r.Accepted);
            if (acceptedRcptCount == 0)
            {
                await TryResetAsync(conn, config.CommandTimeoutMs, pooled, ct);
                var firstFailure = recipientResults.First();
                var anyTransient = recipientResults.Any(r => r.ErrorCategory == SmtpErrorCategory.Transient);
                return new SmtpDeliveryResult
                {
                    Outcome = anyTransient ? EmailDeliveryStatus.Failed : EmailDeliveryStatus.Rejected,
                    ErrorCategory = anyTransient ? SmtpErrorCategory.Transient : firstFailure.ErrorCategory,
                    ResponseCode = firstFailure.ResponseCode,
                    ResponseMessage = firstFailure.ResponseMessage,
                    ErrorMessage = $"All recipients rejected. First error: SMTP {firstFailure.ResponseCode}: {firstFailure.ResponseMessage}",
                    DurationMs = sw.ElapsedMilliseconds,
                    ProtocolTranscript = string.Join("\n", transcript),
                    RecipientResults = recipientResults
                };
            }

            // DATA
            var dataResp = await _commandExecutor.ExecuteAsync(
                conn,
                "DATA",
                config.CommandTimeoutMs,
                transcript: transcript,
                ct: ct);

            if (dataResp.Code != 354)
            {
                await TryResetAsync(conn, config.CommandTimeoutMs, pooled, ct);
                var res = BuildFailureResult(dataResp, sw.ElapsedMilliseconds, transcript);
                res.RecipientResults = recipientResults;
                return res;
            }

            // Dot-stuff message and append CRLF.CRLF
            var stuffedPayload = ApplyDotStuffingAndTerminator(rawMimeMessage);
            transcript.Add($"C: <MIME payload: {rawMimeMessage.Length} bytes>");

            dataTerminatorSent = true;
            await conn.WriteRawAsync(stuffedPayload, config.CommandTimeoutMs, ct);

            var finalResp = await _responseParser.ReadResponseAsync(conn, config.CommandTimeoutMs, ct);
            foreach (var line in finalResp.RawText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
                transcript.Add($"S: {line}");

            sw.Stop();

            if (finalResp.IsPositiveCompletion)
            {
                bool allAccepted = acceptedRcptCount == recipientResults.Count;
                return new SmtpDeliveryResult
                {
                    Outcome = allAccepted ? EmailDeliveryStatus.AcceptedByServer : EmailDeliveryStatus.PartiallyAccepted,
                    ErrorCategory = SmtpErrorCategory.None,
                    ResponseCode = finalResp.Code,
                    ResponseMessage = string.Join(" ", finalResp.Lines),
                    DurationMs = sw.ElapsedMilliseconds,
                    ProtocolTranscript = string.Join("\n", transcript),
                    RecipientResults = recipientResults
                };
            }

            var failResult = BuildFailureResult(finalResp, sw.ElapsedMilliseconds, transcript);
            failResult.RecipientResults = recipientResults;
            return failResult;
        }
        catch (SmtpProtocolException ex)
        {
            if (pooled != null) pooled.IsHealthy = false;
            sw.Stop();
            return new SmtpDeliveryResult
            {
                Outcome = ex.Category == SmtpErrorCategory.Permanent ? EmailDeliveryStatus.Rejected : EmailDeliveryStatus.Failed,
                ErrorCategory = ex.Category,
                ResponseCode = ex.ResponseCode,
                ErrorMessage = ex.Message,
                DurationMs = sw.ElapsedMilliseconds,
                ProtocolTranscript = string.Join("\n", transcript)
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && dataTerminatorSent)
        {
            if (pooled != null) pooled.IsHealthy = false;
            sw.Stop();
            return new SmtpDeliveryResult
            {
                Outcome = EmailDeliveryStatus.UnknownOutcome,
                ErrorCategory = SmtpErrorCategory.UnknownOutcome,
                ErrorMessage = "Operation cancelled after DATA submission before receiving final server response.",
                DurationMs = sw.ElapsedMilliseconds,
                ProtocolTranscript = string.Join("\n", transcript)
            };
        }
        catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or AuthenticationException)
        {
            if (pooled != null) pooled.IsHealthy = false;
            sw.Stop();

            if (dataTerminatorSent)
            {
                // Connection lost AFTER DATA payload was submitted, BEFORE final 250/4xx/5xx response.
                // Do NOT blindly retry; outcome is unknown (server may have queued/delivered it).
                return new SmtpDeliveryResult
                {
                    Outcome = EmailDeliveryStatus.UnknownOutcome,
                    ErrorCategory = SmtpErrorCategory.UnknownOutcome,
                    ErrorMessage = $"Connection lost after DATA submission before receiving final server response: {ex.Message}",
                    DurationMs = sw.ElapsedMilliseconds,
                    ProtocolTranscript = string.Join("\n", transcript)
                };
            }

            return new SmtpDeliveryResult
            {
                Outcome = EmailDeliveryStatus.Failed,
                ErrorCategory = SmtpErrorCategory.Network,
                ErrorMessage = ex.Message,
                DurationMs = sw.ElapsedMilliseconds,
                ProtocolTranscript = string.Join("\n", transcript)
            };
        }
        finally
        {
            if (pooled != null)
            {
                await pooled.DisposeAsync();
            }
        }
    }

    public async Task<SmtpValidationResult> ValidateConnectionAsync(
        SmtpConfiguration config,
        string? plainPassword,
        CancellationToken ct = default)
    {
        if (_connectionPool is SmtpConnectionPool concretePool)
        {
            ISmtpConnection? conn = null;
            try
            {
                var (connection, transcript) = await concretePool.CreateAndInitializeConnectionWithTranscriptAsync(config, plainPassword, ct);
                conn = connection;
                var noop = await _commandExecutor.ExecuteAsync(conn, "NOOP", config.CommandTimeoutMs, transcript: transcript, ct: ct);
                await _commandExecutor.ExecuteAsync(conn, "QUIT", config.CommandTimeoutMs, transcript: transcript, ct: ct);

                return new SmtpValidationResult
                {
                    IsValid = noop.IsPositiveCompletion,
                    Message = noop.IsPositiveCompletion ? "SMTP connection, TLS, and authentication validated successfully." : $"NOOP failed: {noop.Code}",
                    Capabilities = conn.Capabilities,
                    ProtocolTranscript = string.Join("\n", transcript)
                };
            }
            catch (Exception ex)
            {
                return new SmtpValidationResult
                {
                    IsValid = false,
                    Message = ex.Message
                };
            }
            finally
            {
                if (conn != null)
                    await conn.DisposeAsync();
            }
        }

        try
        {
            await using var pooled = await _connectionPool.AcquireAsync(config, plainPassword, ct);
            return new SmtpValidationResult
            {
                IsValid = true,
                Message = "SMTP connection validated successfully.",
                Capabilities = pooled.Connection.Capabilities
            };
        }
        catch (Exception ex)
        {
            return new SmtpValidationResult
            {
                IsValid = false,
                Message = ex.Message
            };
        }
    }

    private async Task TryResetAsync(ISmtpConnection conn, int timeoutMs, PooledSmtpConnection pooled, CancellationToken ct)
    {
        try
        {
            var rset = await _commandExecutor.ExecuteAsync(conn, "RSET", timeoutMs, ct: ct);
            if (!rset.IsPositiveCompletion)
                pooled.IsHealthy = false;
        }
        catch
        {
            pooled.IsHealthy = false;
        }
    }

    private static SmtpDeliveryResult BuildFailureResult(SmtpResponse response, long durationMs, List<string> transcript)
    {
        var category = SmtpResponseParser.ClassifyStatusCode(response.Code);
        return new SmtpDeliveryResult
        {
            Outcome = category == SmtpErrorCategory.Permanent ? EmailDeliveryStatus.Rejected : EmailDeliveryStatus.Failed,
            ErrorCategory = category,
            ResponseCode = response.Code,
            ResponseMessage = string.Join(" ", response.Lines),
            ErrorMessage = $"SMTP {response.Code}: {string.Join(" ", response.Lines)}",
            DurationMs = durationMs,
            ProtocolTranscript = string.Join("\n", transcript)
        };
    }

    /// <summary>
    /// Applies RFC 5321 Section 4.5.2 transparency (dot-stuffing) and appends CRLF.CRLF terminator.
    /// Any line starting with '.' gets an additional '.' prepended.
    /// </summary>
    public static byte[] ApplyDotStuffingAndTerminator(byte[] rawMimeMessage)
    {
        using var output = new MemoryStream(rawMimeMessage.Length + 64);
        bool atLineStart = true;

        for (int i = 0; i < rawMimeMessage.Length; i++)
        {
            byte b = rawMimeMessage[i];
            if (atLineStart && b == (byte)'.')
            {
                output.WriteByte((byte)'.');
            }

            output.WriteByte(b);
            atLineStart = (b == (byte)'\n');
        }

        // Ensure message ends with CRLF before the final '.' CRLF
        if (rawMimeMessage.Length < 2 ||
            rawMimeMessage[^2] != (byte)'\r' ||
            rawMimeMessage[^1] != (byte)'\n')
        {
            output.Write("\r\n"u8);
        }

        output.Write(".\r\n"u8);
        return output.ToArray();
    }

    private static bool IsAscii(string value) => value.All(c => c <= 127);
}

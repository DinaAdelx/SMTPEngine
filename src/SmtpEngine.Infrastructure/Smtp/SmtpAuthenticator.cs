using System.Text;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Exceptions;
using SmtpEngine.Domain.Interfaces;

namespace SmtpEngine.Infrastructure.Smtp;

public sealed class SmtpAuthenticator : ISmtpAuthenticator
{
    private readonly ISmtpCommandExecutor _executor;
    private readonly bool _allowInsecurePlaintextAuth;

    public SmtpAuthenticator(ISmtpCommandExecutor executor, bool allowInsecurePlaintextAuth = false)
    {
        _executor = executor;
        _allowInsecurePlaintextAuth = allowInsecurePlaintextAuth;
    }

    public async Task AuthenticateAsync(
        ISmtpConnection connection,
        SmtpConfiguration config,
        string? plainPassword,
        IList<string> transcript,
        CancellationToken ct = default)
    {
        if (config.AuthMechanism == SmtpAuthMechanism.None)
            return;

        if (!connection.IsTlsActive && !_allowInsecurePlaintextAuth)
        {
            throw new SmtpProtocolException(
                "Refusing to transmit SMTP authentication credentials over an unencrypted connection. TLS is required.",
                category: SmtpErrorCategory.Configuration);
        }

        if (string.IsNullOrWhiteSpace(config.Username) || string.IsNullOrEmpty(plainPassword))
        {
            throw new SmtpProtocolException(
                "SMTP username and password are required for the configured authentication mechanism.",
                category: SmtpErrorCategory.Configuration);
        }

        switch (config.AuthMechanism)
        {
            case SmtpAuthMechanism.Plain:
                await AuthenticatePlainAsync(connection, config, plainPassword, transcript, ct);
                break;

            case SmtpAuthMechanism.Login:
                await AuthenticateLoginAsync(connection, config, plainPassword, transcript, ct);
                break;

            default:
                throw new SmtpProtocolException(
                    $"Unsupported authentication mechanism: {config.AuthMechanism}",
                    category: SmtpErrorCategory.Configuration);
        }

        connection.IsAuthenticated = true;
    }

    private async Task AuthenticatePlainAsync(
        ISmtpConnection connection,
        SmtpConfiguration config,
        string plainPassword,
        IList<string> transcript,
        CancellationToken ct)
    {
        // RFC 4616: [authzid] UTF8NUL authcid UTF8NUL passwd
        var payload = $"\0{config.Username}\0{plainPassword}";
        var base64Payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));

        var response = await _executor.ExecuteAsync(
            connection,
            $"AUTH PLAIN {base64Payload}",
            config.CommandTimeoutMs,
            redactedDisplay: "AUTH PLAIN [REDACTED]",
            transcript: transcript,
            ct: ct);

        if (response.Code == 334)
        {
            response = await _executor.ExecuteAsync(
                connection,
                base64Payload,
                config.CommandTimeoutMs,
                redactedDisplay: "[REDACTED AUTH PAYLOAD]",
                transcript: transcript,
                ct: ct);
        }

        if (response.Code != 235)
        {
            throw new SmtpAuthenticationException(
                $"AUTH PLAIN failed with code {response.Code}: {string.Join(" ", response.Lines)}",
                response.Code);
        }
    }

    private async Task AuthenticateLoginAsync(
        ISmtpConnection connection,
        SmtpConfiguration config,
        string plainPassword,
        IList<string> transcript,
        CancellationToken ct)
    {
        var initResponse = await _executor.ExecuteAsync(
            connection,
            "AUTH LOGIN",
            config.CommandTimeoutMs,
            transcript: transcript,
            ct: ct);

        if (initResponse.Code != 334)
        {
            throw new SmtpAuthenticationException(
                $"AUTH LOGIN rejected with code {initResponse.Code}: {string.Join(" ", initResponse.Lines)}",
                initResponse.Code);
        }

        var userBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(config.Username!));
        var userResponse = await _executor.ExecuteAsync(
            connection,
            userBase64,
            config.CommandTimeoutMs,
            redactedDisplay: "[REDACTED USERNAME]",
            transcript: transcript,
            ct: ct);

        if (userResponse.Code != 334)
        {
            throw new SmtpAuthenticationException(
                $"AUTH LOGIN username rejected with code {userResponse.Code}: {string.Join(" ", userResponse.Lines)}",
                userResponse.Code);
        }

        var passBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(plainPassword));
        var passResponse = await _executor.ExecuteAsync(
            connection,
            passBase64,
            config.CommandTimeoutMs,
            redactedDisplay: "[REDACTED PASSWORD]",
            transcript: transcript,
            ct: ct);

        if (passResponse.Code != 235)
        {
            throw new SmtpAuthenticationException(
                $"AUTH LOGIN failed with code {passResponse.Code}: {string.Join(" ", passResponse.Lines)}",
                passResponse.Code);
        }
    }
}

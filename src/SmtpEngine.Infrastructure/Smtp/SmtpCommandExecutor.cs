using SmtpEngine.Domain.Interfaces;
using SmtpEngine.Domain.Models;

namespace SmtpEngine.Infrastructure.Smtp;

public sealed class SmtpCommandExecutor : ISmtpCommandExecutor
{
    private readonly ISmtpResponseParser _responseParser;

    public SmtpCommandExecutor(ISmtpResponseParser responseParser)
    {
        _responseParser = responseParser;
    }

    public async Task<SmtpResponse> ExecuteAsync(
        ISmtpConnection connection,
        string command,
        int timeoutMs,
        string? redactedDisplay = null,
        IList<string>? transcript = null,
        CancellationToken ct = default)
    {
        transcript?.Add($"C: {redactedDisplay ?? command}");
        await connection.WriteLineAsync(command, timeoutMs, ct);
        var response = await _responseParser.ReadResponseAsync(connection, timeoutMs, ct);
        foreach (var line in response.RawText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            transcript?.Add($"S: {line}");
        }
        return response;
    }
}

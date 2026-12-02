using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Models;

namespace SmtpEngine.Domain.Interfaces;

public interface ISmtpConnection : IAsyncDisposable
{
    Guid ConnectionId { get; }
    bool IsConnected { get; }
    bool IsTlsActive { get; }
    bool IsAuthenticated { get; set; }
    DateTime LastUsedAtUtc { get; set; }
    SmtpCapabilities Capabilities { get; set; }

    Task ConnectAsync(string host, int port, int timeoutMs, bool implicitTls, RemoteCertificateValidationCallback? certValidator = null, X509RevocationMode revocationMode = X509RevocationMode.Online, CancellationToken ct = default);
    Task UpgradeToTlsAsync(string targetHost, RemoteCertificateValidationCallback? certValidator = null, X509RevocationMode revocationMode = X509RevocationMode.Online, CancellationToken ct = default);
    Task WriteLineAsync(string line, int timeoutMs, CancellationToken ct = default);
    Task WriteRawAsync(ReadOnlyMemory<byte> data, int timeoutMs, CancellationToken ct = default);
    Task<string?> ReadLineAsync(int timeoutMs, CancellationToken ct = default);
}

public interface ISmtpResponseParser
{
    Task<SmtpResponse> ReadResponseAsync(ISmtpConnection connection, int timeoutMs, CancellationToken ct = default);
    SmtpCapabilities ParseEhloCapabilities(SmtpResponse ehloResponse);
}

public interface ISmtpCommandExecutor
{
    Task<SmtpResponse> ExecuteAsync(
        ISmtpConnection connection,
        string command,
        int timeoutMs,
        string? redactedDisplay = null,
        IList<string>? transcript = null,
        CancellationToken ct = default);
}

public interface ISmtpAuthenticator
{
    Task AuthenticateAsync(
        ISmtpConnection connection,
        SmtpConfiguration config,
        string? plainPassword,
        IList<string> transcript,
        CancellationToken ct = default);
}

public interface ISmtpClient
{
    Task<SmtpDeliveryResult> SendAsync(
        SmtpConfiguration config,
        string? plainPassword,
        string envelopeFrom,
        IReadOnlyList<string> envelopeRecipients,
        byte[] rawMimeMessage,
        CancellationToken ct = default);

    Task<SmtpValidationResult> ValidateConnectionAsync(
        SmtpConfiguration config,
        string? plainPassword,
        CancellationToken ct = default);
}

public interface ISmtpConnectionPool : IAsyncDisposable
{
    Task<PooledSmtpConnection> AcquireAsync(
        SmtpConfiguration config,
        string? plainPassword,
        CancellationToken ct = default);

    Task ReleaseAsync(PooledSmtpConnection pooledConnection, bool isHealthy);
    Task InvalidateConfigurationAsync(Guid configurationId);
}

public sealed class PooledSmtpConnection : IAsyncDisposable
{
    public ISmtpConnection Connection { get; }
    public Guid ConfigurationId { get; }
    public bool IsHealthy { get; set; } = true;
    private readonly ISmtpConnectionPool _pool;
    private bool _released;

    public PooledSmtpConnection(ISmtpConnection connection, Guid configurationId, ISmtpConnectionPool pool)
    {
        Connection = connection;
        ConfigurationId = configurationId;
        _pool = pool;
    }

    public async ValueTask DisposeAsync()
    {
        if (_released) return;
        _released = true;
        await _pool.ReleaseAsync(this, IsHealthy);
    }
}

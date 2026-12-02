using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using SmtpEngine.Domain.Interfaces;
using SmtpEngine.Domain.Models;

namespace SmtpEngine.Infrastructure.Smtp;

public sealed class TcpSmtpConnection : ISmtpConnection
{
    private TcpClient? _tcpClient;
    private Stream? _activeStream;
    private readonly byte[] _readBuffer = new byte[4096];
    private int _bufferPos;
    private int _bufferLen;
    private bool _disposed;

    public Guid ConnectionId { get; } = Guid.NewGuid();
    public bool IsConnected => _tcpClient is { Connected: true } && _activeStream != null && !_disposed;
    public bool IsTlsActive { get; private set; }
    public bool IsAuthenticated { get; set; }
    public DateTime LastUsedAtUtc { get; set; } = DateTime.UtcNow;
    public SmtpCapabilities Capabilities { get; set; } = new();

    public async Task ConnectAsync(
        string host,
        int port,
        int timeoutMs,
        bool implicitTls,
        RemoteCertificateValidationCallback? certValidator = null,
        X509RevocationMode revocationMode = X509RevocationMode.Online,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _tcpClient = new TcpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        try
        {
            await _tcpClient.ConnectAsync(host, port, cts.Token);
            _activeStream = _tcpClient.GetStream();

            if (implicitTls)
            {
                await UpgradeToTlsAsync(host, certValidator, revocationMode, cts.Token);
            }

            LastUsedAtUtc = DateTime.UtcNow;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out connecting to SMTP server {host}:{port} after {timeoutMs}ms.");
        }
    }

    public async Task UpgradeToTlsAsync(
        string targetHost,
        RemoteCertificateValidationCallback? certValidator = null,
        X509RevocationMode revocationMode = X509RevocationMode.Online,
        CancellationToken ct = default)
    {
        if (_activeStream == null)
            throw new InvalidOperationException("Cannot upgrade to TLS before establishing a TCP connection.");

        var sslStream = new SslStream(
            _activeStream,
            leaveInnerStreamOpen: false,
            userCertificateValidationCallback: certValidator);

        var options = new SslClientAuthenticationOptions
        {
            TargetHost = targetHost,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = revocationMode
        };

        await sslStream.AuthenticateAsClientAsync(options, ct);
        _activeStream = sslStream;
        _bufferPos = 0;
        _bufferLen = 0;
        IsTlsActive = true;
        LastUsedAtUtc = DateTime.UtcNow;
    }

    public async Task WriteLineAsync(string line, int timeoutMs, CancellationToken ct = default)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\r\n");
        await WriteRawAsync(bytes, timeoutMs, ct);
    }

    public async Task WriteRawAsync(ReadOnlyMemory<byte> data, int timeoutMs, CancellationToken ct = default)
    {
        if (_activeStream == null)
            throw new InvalidOperationException("SMTP connection is not open.");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        try
        {
            await _activeStream.WriteAsync(data, cts.Token);
            await _activeStream.FlushAsync(cts.Token);
            LastUsedAtUtc = DateTime.UtcNow;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"SMTP write operation timed out after {timeoutMs}ms.");
        }
    }

    public async Task<string?> ReadLineAsync(int timeoutMs, CancellationToken ct = default)
    {
        if (_activeStream == null)
            throw new InvalidOperationException("SMTP connection is not open.");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        using var lineBuffer = new MemoryStream(256);

        try
        {
            while (true)
            {
                if (_bufferPos >= _bufferLen)
                {
                    _bufferPos = 0;
                    _bufferLen = await _activeStream.ReadAsync(_readBuffer.AsMemory(0, _readBuffer.Length), cts.Token);
                    if (_bufferLen == 0)
                    {
                        if (lineBuffer.Length == 0)
                            return null;
                        break;
                    }
                }

                byte b = _readBuffer[_bufferPos++];
                if (b == '\n')
                {
                    break;
                }
                if (b != '\r')
                {
                    lineBuffer.WriteByte(b);
                }
            }

            LastUsedAtUtc = DateTime.UtcNow;
            return Encoding.UTF8.GetString(lineBuffer.GetBuffer(), 0, (int)lineBuffer.Length);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"SMTP read operation timed out after {timeoutMs}ms.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        if (_activeStream != null)
        {
            try { await _activeStream.DisposeAsync(); } catch { /* best-effort cleanup */ }
            _activeStream = null;
        }

        if (_tcpClient != null)
        {
            try { _tcpClient.Dispose(); } catch { /* best-effort cleanup */ }
            _tcpClient = null;
        }
    }
}

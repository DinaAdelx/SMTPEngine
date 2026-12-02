using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Exceptions;
using SmtpEngine.Domain.Interfaces;

namespace SmtpEngine.Infrastructure.Smtp;

public sealed class SmtpConnectionPoolOptions
{
    public int GlobalMaxConcurrentConnections { get; set; } = 20;
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(60);
    public string LocalHeloDomain { get; set; } = "localhost";
    public X509RevocationMode CertificateRevocationMode { get; set; } = X509RevocationMode.Online;
    public Func<Guid, RemoteCertificateValidationCallback?>? CertificateValidatorResolver { get; set; }
}

public sealed class SmtpConnectionPool : ISmtpConnectionPool
{
    private readonly Func<ISmtpConnection> _connectionFactory;
    private readonly ISmtpResponseParser _responseParser;
    private readonly ISmtpCommandExecutor _commandExecutor;
    private readonly ISmtpAuthenticator _authenticator;
    private readonly SmtpConnectionPoolOptions _options;

    private readonly SemaphoreSlim _globalSemaphore;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _configSemaphores = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentQueue<ISmtpConnection>> _idleConnections = new();
    private readonly ConcurrentDictionary<Guid, int> _configMaxLimits = new();
    private bool _disposed;

    public SmtpConnectionPool(
        Func<ISmtpConnection> connectionFactory,
        ISmtpResponseParser responseParser,
        ISmtpCommandExecutor commandExecutor,
        ISmtpAuthenticator authenticator,
        SmtpConnectionPoolOptions? options = null)
    {
        _connectionFactory = connectionFactory;
        _responseParser = responseParser;
        _commandExecutor = commandExecutor;
        _authenticator = authenticator;
        _options = options ?? new SmtpConnectionPoolOptions();
        _globalSemaphore = new SemaphoreSlim(_options.GlobalMaxConcurrentConnections, _options.GlobalMaxConcurrentConnections);
    }

    public async Task<PooledSmtpConnection> AcquireAsync(
        SmtpConfiguration config,
        string? plainPassword,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var maxPerConfig = Math.Max(1, config.MaxConcurrentConnections);
        var configSemaphore = _configSemaphores.GetOrAdd(config.Id, _ =>
        {
            _configMaxLimits[config.Id] = maxPerConfig;
            return new SemaphoreSlim(maxPerConfig, maxPerConfig);
        });

        await _globalSemaphore.WaitAsync(ct);
        try
        {
            await configSemaphore.WaitAsync(ct);
        }
        catch
        {
            _globalSemaphore.Release();
            throw;
        }

        try
        {
            var queue = _idleConnections.GetOrAdd(config.Id, _ => new ConcurrentQueue<ISmtpConnection>());

            while (queue.TryDequeue(out var existing))
            {
                if (IsConnectionReusable(existing))
                {
                    try
                    {
                        var noop = await _commandExecutor.ExecuteAsync(existing, "NOOP", config.CommandTimeoutMs, ct: ct);
                        if (noop.IsPositiveCompletion)
                        {
                            return new PooledSmtpConnection(existing, config.Id, this);
                        }
                    }
                    catch
                    {
                        // Stale connection; dispose and try next or create new
                    }
                }

                await existing.DisposeAsync();
            }

            var fresh = await CreateAndInitializeConnectionAsync(config, plainPassword, ct);
            return new PooledSmtpConnection(fresh, config.Id, this);
        }
        catch
        {
            configSemaphore.Release();
            _globalSemaphore.Release();
            throw;
        }
    }

    public async Task ReleaseAsync(PooledSmtpConnection pooledConnection, bool isHealthy)
    {
        try
        {
            if (!_disposed && isHealthy && pooledConnection.Connection.IsConnected)
            {
                pooledConnection.Connection.LastUsedAtUtc = DateTime.UtcNow;
                var queue = _idleConnections.GetOrAdd(pooledConnection.ConfigurationId, _ => new ConcurrentQueue<ISmtpConnection>());
                queue.Enqueue(pooledConnection.Connection);
            }
            else
            {
                await pooledConnection.Connection.DisposeAsync();
            }
        }
        finally
        {
            if (_configSemaphores.TryGetValue(pooledConnection.ConfigurationId, out var configSemaphore))
            {
                configSemaphore.Release();
            }
            _globalSemaphore.Release();
        }
    }

    public async Task InvalidateConfigurationAsync(Guid configurationId)
    {
        if (_idleConnections.TryRemove(configurationId, out var queue))
        {
            while (queue.TryDequeue(out var conn))
            {
                await conn.DisposeAsync();
            }
        }
    }

    private bool IsConnectionReusable(ISmtpConnection conn)
    {
        if (!conn.IsConnected) return false;
        return (DateTime.UtcNow - conn.LastUsedAtUtc) < _options.IdleTimeout;
    }

    internal async Task<(ISmtpConnection Connection, List<string> Transcript)> CreateAndInitializeConnectionWithTranscriptAsync(
        SmtpConfiguration config,
        string? plainPassword,
        CancellationToken ct)
    {
        var transcript = new List<string>();
        var connection = _connectionFactory();
        var certValidator = _options.CertificateValidatorResolver?.Invoke(config.Id);

        try
        {
            await connection.ConnectAsync(
                config.Host,
                config.Port,
                config.ConnectionTimeoutMs,
                implicitTls: config.TlsMode == TlsMode.ImplicitTls,
                certValidator: certValidator,
                revocationMode: _options.CertificateRevocationMode,
                ct: ct);

            // Read initial 220 server greeting
            var greeting = await _responseParser.ReadResponseAsync(connection, config.CommandTimeoutMs, ct);
            foreach (var line in greeting.RawText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
                transcript.Add($"S: {line}");

            if (greeting.Code != 220)
            {
                throw new SmtpProtocolException(
                    $"SMTP server rejected connection with {greeting.Code}: {string.Join(" ", greeting.Lines)}",
                    greeting.Code,
                    SmtpResponseParser.ClassifyStatusCode(greeting.Code));
            }

            // Send EHLO (with HELO fallback)
            var ehloResponse = await _commandExecutor.ExecuteAsync(
                connection,
                $"EHLO {_options.LocalHeloDomain}",
                config.CommandTimeoutMs,
                transcript: transcript,
                ct: ct);

            if (ehloResponse.Code is 500 or 502)
            {
                ehloResponse = await _commandExecutor.ExecuteAsync(
                    connection,
                    $"HELO {_options.LocalHeloDomain}",
                    config.CommandTimeoutMs,
                    transcript: transcript,
                    ct: ct);
            }

            if (!ehloResponse.IsPositiveCompletion)
            {
                throw new SmtpProtocolException(
                    $"EHLO/HELO failed with {ehloResponse.Code}: {string.Join(" ", ehloResponse.Lines)}",
                    ehloResponse.Code,
                    SmtpResponseParser.ClassifyStatusCode(ehloResponse.Code));
            }

            connection.Capabilities = _responseParser.ParseEhloCapabilities(ehloResponse);

            // STARTTLS negotiation if configured
            if (config.TlsMode == TlsMode.StartTls && !connection.IsTlsActive)
            {
                if (!connection.Capabilities.SupportsStartTls)
                {
                    throw new SmtpProtocolException(
                        "SMTP server does not advertise STARTTLS capability, but TlsMode.StartTls is required.",
                        category: SmtpErrorCategory.Configuration);
                }

                var startTlsResp = await _commandExecutor.ExecuteAsync(
                    connection,
                    "STARTTLS",
                    config.CommandTimeoutMs,
                    transcript: transcript,
                    ct: ct);

                if (startTlsResp.Code != 220)
                {
                    throw new SmtpProtocolException(
                        $"STARTTLS failed with code {startTlsResp.Code}: {string.Join(" ", startTlsResp.Lines)}",
                        startTlsResp.Code,
                        SmtpResponseParser.ClassifyStatusCode(startTlsResp.Code));
                }

                await connection.UpgradeToTlsAsync(config.Host, certValidator, _options.CertificateRevocationMode, ct);

                // RFC 3207: Must re-issue EHLO after STARTTLS
                ehloResponse = await _commandExecutor.ExecuteAsync(
                    connection,
                    $"EHLO {_options.LocalHeloDomain}",
                    config.CommandTimeoutMs,
                    transcript: transcript,
                    ct: ct);

                if (!ehloResponse.IsPositiveCompletion)
                {
                    throw new SmtpProtocolException(
                        $"Post-STARTTLS EHLO failed with {ehloResponse.Code}: {string.Join(" ", ehloResponse.Lines)}",
                        ehloResponse.Code,
                        SmtpResponseParser.ClassifyStatusCode(ehloResponse.Code));
                }

                connection.Capabilities = _responseParser.ParseEhloCapabilities(ehloResponse);
            }

            // Authenticate if configured
            await _authenticator.AuthenticateAsync(connection, config, plainPassword, transcript, ct);

            return (connection, transcript);
        }
        catch (AuthenticationException ex)
        {
            await connection.DisposeAsync();
            throw new SmtpProtocolException(
                $"TLS certificate validation or handshake failed: {ex.Message}",
                category: SmtpErrorCategory.Configuration,
                innerException: ex);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task<ISmtpConnection> CreateAndInitializeConnectionAsync(
        SmtpConfiguration config,
        string? plainPassword,
        CancellationToken ct)
    {
        var (connection, _) = await CreateAndInitializeConnectionWithTranscriptAsync(config, plainPassword, ct);
        return connection;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var kvp in _idleConnections)
        {
            while (kvp.Value.TryDequeue(out var conn))
            {
                await conn.DisposeAsync();
            }
        }

        _idleConnections.Clear();
        foreach (var sem in _configSemaphores.Values)
            sem.Dispose();
        _globalSemaphore.Dispose();
    }
}

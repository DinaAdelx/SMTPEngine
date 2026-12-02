using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SmtpEngine.Tests.Infrastructure;

public sealed record ReceivedSmtpMessage(
    string MailFrom,
    IReadOnlyList<string> RcptTo,
    string RawData,
    bool TlsUsed,
    string? AuthenticatedUser);

public sealed class FakeSmtpServerOptions
{
    public bool SupportStartTls { get; set; } = true;
    public bool ImplicitTls { get; set; }
    public bool UseInvalidCertificate { get; set; }
    public string? ExpectedUsername { get; set; }
    public string? ExpectedPassword { get; set; }
    public long? MaxSizeBytes { get; set; }
    public int Transient450Remaining { get; set; }
    public bool ReturnPermanent550 { get; set; }
    public int DelayBeforeGreetingMs { get; set; }
    public int DelayBeforeDataResponseMs { get; set; }
    public bool DropConnectionAfterDataTerminator { get; set; }
    public List<string>? ExtraEhloExtensions { get; set; }
    public HashSet<string>? RejectRecipients { get; set; }
    public bool SupportSmtpUtf8 { get; set; }
}

public sealed class FakeSmtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private int _transientRemaining;

    public FakeSmtpServerOptions Options { get; }
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public X509Certificate2 ServerCertificate { get; }
    public ConcurrentBag<ReceivedSmtpMessage> ReceivedMessages { get; } = new();
    public int ConnectionCount => _connectionCount;
    private int _connectionCount;

    public FakeSmtpServer(FakeSmtpServerOptions? options = null)
    {
        Options = options ?? new FakeSmtpServerOptions();
        _transientRemaining = Options.Transient450Remaining;
        ServerCertificate = CreateSelfSignedCert(Options.UseInvalidCertificate ? "wrong-host.invalid" : "localhost");
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                Interlocked.Increment(ref _connectionCount);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using var _ = client;
        Stream stream = client.GetStream();
        bool tlsUsed = false;

        try
        {
            if (Options.DelayBeforeGreetingMs > 0)
                await Task.Delay(Options.DelayBeforeGreetingMs, ct);

            if (Options.ImplicitTls)
            {
                var ssl = new SslStream(stream, false);
                await ssl.AuthenticateAsServerAsync(ServerCertificate, false, SslProtocols.Tls12 | SslProtocols.Tls13, false);
                stream = ssl;
                tlsUsed = true;
            }

            await WriteLineAsync(stream, "220 localhost FakeSmtpServer ESMTP ready", ct);

            string? mailFrom = null;
            var rcptTo = new List<string>();
            string? authUser = null;

            while (!ct.IsCancellationRequested)
            {
                var line = await ReadLineAsync(stream, ct);
                if (line == null) break;

                var upper = line.ToUpperInvariant();

                if (upper.StartsWith("EHLO ") || upper == "EHLO")
                {
                    var extensions = new List<string> { "localhost Hello" };
                    if (Options.SupportStartTls && !tlsUsed) extensions.Add("STARTTLS");
                    extensions.Add("AUTH PLAIN LOGIN");
                    if (Options.MaxSizeBytes.HasValue) extensions.Add($"SIZE {Options.MaxSizeBytes.Value}");
                    extensions.Add("8BITMIME");
                    if (Options.SupportSmtpUtf8) extensions.Add("SMTPUTF8");
                    if (Options.ExtraEhloExtensions != null)
                        extensions.AddRange(Options.ExtraEhloExtensions);

                    for (int i = 0; i < extensions.Count; i++)
                    {
                        var sep = i == extensions.Count - 1 ? " " : "-";
                        await WriteLineAsync(stream, $"250{sep}{extensions[i]}", ct);
                    }
                }
                else if (upper.StartsWith("HELO "))
                {
                    await WriteLineAsync(stream, "250 localhost", ct);
                }
                else if (upper == "STARTTLS")
                {
                    if (!Options.SupportStartTls)
                    {
                        await WriteLineAsync(stream, "502 Command not implemented", ct);
                        continue;
                    }
                    await WriteLineAsync(stream, "220 2.0.0 Ready to start TLS", ct);
                    var ssl = new SslStream(stream, false);
                    await ssl.AuthenticateAsServerAsync(ServerCertificate, false, SslProtocols.Tls12 | SslProtocols.Tls13, false);
                    stream = ssl;
                    tlsUsed = true;
                }
                else if (upper.StartsWith("AUTH PLAIN"))
                {
                    string b64;
                    if (line.Length > 11)
                    {
                        b64 = line[11..].Trim();
                    }
                    else
                    {
                        await WriteLineAsync(stream, "334 ", ct);
                        b64 = await ReadLineAsync(stream, ct) ?? string.Empty;
                    }

                    var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                    var parts = decoded.Split('\0');
                    var user = parts.Length > 1 ? parts[1] : string.Empty;
                    var pass = parts.Length > 2 ? parts[2] : string.Empty;

                    if (ValidateCredentials(user, pass))
                    {
                        authUser = user;
                        await WriteLineAsync(stream, "235 2.7.0 Authentication successful", ct);
                    }
                    else
                    {
                        await WriteLineAsync(stream, "535 5.7.8 Authentication credentials invalid", ct);
                    }
                }
                else if (upper == "AUTH LOGIN")
                {
                    await WriteLineAsync(stream, "334 VXNlcm5hbWU6", ct);
                    var userB64 = await ReadLineAsync(stream, ct) ?? string.Empty;
                    await WriteLineAsync(stream, "334 UGFzc3dvcmQ6", ct);
                    var passB64 = await ReadLineAsync(stream, ct) ?? string.Empty;

                    var user = Encoding.UTF8.GetString(Convert.FromBase64String(userB64));
                    var pass = Encoding.UTF8.GetString(Convert.FromBase64String(passB64));

                    if (ValidateCredentials(user, pass))
                    {
                        authUser = user;
                        await WriteLineAsync(stream, "235 2.7.0 Authentication successful", ct);
                    }
                    else
                    {
                        await WriteLineAsync(stream, "535 5.7.8 Authentication credentials invalid", ct);
                    }
                }
                else if (upper.StartsWith("MAIL FROM:"))
                {
                    mailFrom = ExtractAddress(line["MAIL FROM:".Length..]);
                    rcptTo.Clear();
                    await WriteLineAsync(stream, "250 2.1.0 Sender OK", ct);
                }
                else if (upper.StartsWith("RCPT TO:"))
                {
                    var rcptAddr = ExtractAddress(line["RCPT TO:".Length..]);
                    if (Options.ReturnPermanent550 || (Options.RejectRecipients != null && Options.RejectRecipients.Contains(rcptAddr, StringComparer.OrdinalIgnoreCase)))
                    {
                        await WriteLineAsync(stream, "550 5.1.1 Recipient address rejected: User unknown", ct);
                        continue;
                    }

                    if (Interlocked.Decrement(ref _transientRemaining) >= 0)
                    {
                        await WriteLineAsync(stream, "450 4.2.1 Mailbox temporarily unavailable", ct);
                        continue;
                    }

                    rcptTo.Add(rcptAddr);
                    await WriteLineAsync(stream, "250 2.1.5 Recipient OK", ct);
                }
                else if (upper == "DATA")
                {
                    await WriteLineAsync(stream, "354 End data with <CR><LF>.<CR><LF>", ct);
                    var dataSb = new StringBuilder();
                    while (true)
                    {
                        var dataLine = await ReadLineAsync(stream, ct);
                        if (dataLine == null || dataLine == ".")
                            break;

                        // Undo dot-stuffing
                        if (dataLine.StartsWith("..", StringComparison.Ordinal))
                            dataLine = dataLine[1..];

                        dataSb.AppendLine(dataLine);
                    }

                    if (Options.DropConnectionAfterDataTerminator)
                    {
                        // Simulate network drop right after DATA payload is submitted
                        client.Close();
                        return;
                    }

                    if (Options.DelayBeforeDataResponseMs > 0)
                        await Task.Delay(Options.DelayBeforeDataResponseMs, ct);

                    ReceivedMessages.Add(new ReceivedSmtpMessage(
                        mailFrom ?? string.Empty,
                        rcptTo.ToList(),
                        dataSb.ToString(),
                        tlsUsed,
                        authUser));

                    await WriteLineAsync(stream, "250 2.0.0 OK queued as fake-id", ct);
                }
                else if (upper == "NOOP")
                {
                    await WriteLineAsync(stream, "250 2.0.0 OK", ct);
                }
                else if (upper == "RSET")
                {
                    mailFrom = null;
                    rcptTo.Clear();
                    await WriteLineAsync(stream, "250 2.0.0 Reset state", ct);
                }
                else if (upper == "QUIT")
                {
                    await WriteLineAsync(stream, "221 2.0.0 Bye", ct);
                    break;
                }
                else
                {
                    await WriteLineAsync(stream, "500 5.5.2 Syntax error, command unrecognized", ct);
                }
            }
        }
        catch
        {
            // Expected in timeout/disconnect tests
        }
    }

    private bool ValidateCredentials(string user, string pass)
    {
        if (Options.ExpectedUsername == null) return true;
        return user == Options.ExpectedUsername && pass == Options.ExpectedPassword;
    }

    private static string ExtractAddress(string raw)
    {
        var start = raw.IndexOf('<');
        var end = raw.IndexOf('>');
        if (start >= 0 && end > start)
            return raw.Substring(start + 1, end - start - 1).Trim();
        return raw.Trim();
    }

    private static async Task WriteLineAsync(Stream stream, string line, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\r\n");
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(buf.AsMemory(0, 1), ct);
            if (read == 0)
                return ms.Length == 0 ? null : Encoding.UTF8.GetString(ms.ToArray());

            if (buf[0] == '\n')
                break;
            if (buf[0] != '\r')
                ms.WriteByte(buf[0]);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static X509Certificate2 CreateSelfSignedCert(string commonName)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN={commonName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddDnsName(commonName);
        if (commonName == "localhost")
            sanBuilder.AddIpAddress(IPAddress.Loopback);
        req.CertificateExtensions.Add(sanBuilder.Build());

        var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return new X509Certificate2(cert.Export(X509ContentType.Pfx));
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try { await _acceptLoop; } catch { }
        ServerCertificate.Dispose();
        _cts.Dispose();
    }
}

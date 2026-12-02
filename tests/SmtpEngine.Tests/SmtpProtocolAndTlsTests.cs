using System.Text;
using Microsoft.Extensions.DependencyInjection;
using SmtpEngine.Application.Services;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Interfaces;
using SmtpEngine.Domain.Models;
using SmtpEngine.Infrastructure.Smtp;
using SmtpEngine.Tests.Infrastructure;

namespace SmtpEngine.Tests;

public class SmtpProtocolAndTlsTests
{
    [Fact]
    public async Task T01_SuccessfulSmtpConnection()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions { SupportStartTls = false });
        await using var env = new TestEnvironment();
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

        var cfg = await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "LocalDev",
            Host = "127.0.0.1",
            Port = server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com",
            IsDefault = true
        }, null);

        var validation = await deliveryService.ValidateSmtpConfigurationAsync(cfg.Id);
        Assert.True(validation.IsValid, validation.Message);
        Assert.Contains("220 localhost", validation.ProtocolTranscript);
        Assert.Contains("C: EHLO", validation.ProtocolTranscript);
        Assert.Contains("C: QUIT", validation.ProtocolTranscript);
    }

    [Fact]
    public async Task T02_EhloResponseParsing()
    {
        var parser = new SmtpResponseParser();
        var ehlo = new SmtpResponse(250, new[]
        {
            "smtp.example.com Hello",
            "SIZE 35882577",
            "8BITMIME",
            "STARTTLS",
            "AUTH PLAIN LOGIN",
            "PIPELINING"
        }, "250-smtp.example.com Hello\r\n250-SIZE 35882577\r\n250-8BITMIME\r\n250-STARTTLS\r\n250-AUTH PLAIN LOGIN\r\n250 PIPELINING");

        var caps = parser.ParseEhloCapabilities(ehlo);
        Assert.True(caps.SupportsStartTls);
        Assert.True(caps.SupportsAuthPlain);
        Assert.True(caps.SupportsAuthLogin);
        Assert.True(caps.Supports8BitMime);
        Assert.True(caps.SupportsPipelining);
        Assert.Equal(35882577, caps.MaxSizeBytes);
    }

    [Fact]
    public async Task T03_MultilineSmtpResponseParsing()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions
        {
            SupportStartTls = false,
            ExtraEhloExtensions = new List<string> { "CHUNKING", "SMTPUTF8" }
        });

        await using var conn = new TcpSmtpConnection();
        await conn.ConnectAsync("127.0.0.1", server.Port, 5000, implicitTls: false);

        var parser = new SmtpResponseParser();
        var greeting = await parser.ReadResponseAsync(conn, 5000);
        Assert.Equal(220, greeting.Code);

        var executor = new SmtpCommandExecutor(parser);
        var ehloResp = await executor.ExecuteAsync(conn, "EHLO test.local", 5000);

        Assert.Equal(250, ehloResp.Code);
        Assert.True(ehloResp.Lines.Count >= 5);
        Assert.Contains("CHUNKING", ehloResp.Lines);
        Assert.Contains("SMTPUTF8", ehloResp.Lines);
    }

    [Fact]
    public async Task T04_SuccessfulStartTlsNegotiation()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions { SupportStartTls = true });
        await using var env = new TestEnvironment(trustedTestCert: server.ServerCertificate);
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

        var cfg = await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "StartTlsServer",
            Host = "localhost",
            Port = server.Port,
            TlsMode = TlsMode.StartTls,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com"
        }, null);

        var validation = await deliveryService.ValidateSmtpConfigurationAsync(cfg.Id);
        Assert.True(validation.IsValid, validation.Message);
        Assert.Contains("C: STARTTLS", validation.ProtocolTranscript);
    }

    [Fact]
    public async Task T05_InvalidTlsCertificate_ShouldFailValidation()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions
        {
            SupportStartTls = true,
            UseInvalidCertificate = true // CN=wrong-host.invalid instead of localhost
        });
        await using var env = new TestEnvironment(trustedTestCert: server.ServerCertificate);
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

        var cfg = await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "BadCertServer",
            Host = "localhost",
            Port = server.Port,
            TlsMode = TlsMode.StartTls,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com"
        }, null);

        var validation = await deliveryService.ValidateSmtpConfigurationAsync(cfg.Id);
        Assert.False(validation.IsValid);
        Assert.Contains("TLS", validation.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task T06_SuccessfulAuthLogin_AndCredentialsNeverLogged()
    {
        const string secretPass = "SuperSecret!Pass123";
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions
        {
            SupportStartTls = true,
            ExpectedUsername = "smtpuser",
            ExpectedPassword = secretPass
        });
        await using var env = new TestEnvironment(trustedTestCert: server.ServerCertificate);
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

        var cfg = await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "AuthLoginServer",
            Host = "localhost",
            Port = server.Port,
            Username = "smtpuser",
            TlsMode = TlsMode.StartTls,
            AuthMechanism = SmtpAuthMechanism.Login,
            SenderAddress = "sender@example.com"
        }, secretPass);

        // Verify password is encrypted at rest
        Assert.NotNull(cfg.EncryptedPassword);
        Assert.DoesNotContain(secretPass, cfg.EncryptedPassword);

        var validation = await deliveryService.ValidateSmtpConfigurationAsync(cfg.Id);
        Assert.True(validation.IsValid, validation.Message);
        Assert.Contains("C: AUTH LOGIN", validation.ProtocolTranscript);
        Assert.Contains("[REDACTED PASSWORD]", validation.ProtocolTranscript);
        Assert.DoesNotContain(secretPass, validation.ProtocolTranscript);
        Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(secretPass)), validation.ProtocolTranscript);
    }

    [Fact]
    public async Task T07_FailedAuthentication_ShouldReturnAuthError()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions
        {
            SupportStartTls = true,
            ExpectedUsername = "smtpuser",
            ExpectedPassword = "CorrectPassword"
        });
        await using var env = new TestEnvironment(trustedTestCert: server.ServerCertificate);
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

        var cfg = await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "AuthFailServer",
            Host = "localhost",
            Port = server.Port,
            Username = "smtpuser",
            TlsMode = TlsMode.StartTls,
            AuthMechanism = SmtpAuthMechanism.Plain,
            SenderAddress = "sender@example.com"
        }, "WrongPassword");

        var msg = new EmailMessage
        {
            SmtpConfigurationId = cfg.Id,
            Subject = "Auth Test",
            TextBody = "Hello",
            Recipients = { new EmailRecipient { Address = "rcpt@example.com" } }
        };

        var result = await deliveryService.SendEmailAsync(msg, queueForBackground: false);
        Assert.Equal(EmailDeliveryStatus.Failed, result.Status);
        Assert.Single(result.DeliveryAttempts);
        Assert.Equal(SmtpErrorCategory.Authentication, result.DeliveryAttempts.First().ErrorCategory);
        Assert.Equal(535, result.DeliveryAttempts.First().SmtpResponseCode);
    }

    [Fact]
    public async Task T15_SmtpConnectionTimeout()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions
        {
            SupportStartTls = false,
            DelayBeforeGreetingMs = 2000
        });
        await using var env = new TestEnvironment();
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

        var cfg = await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "SlowServer",
            Host = "127.0.0.1",
            Port = server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            ConnectionTimeoutMs = 200,
            CommandTimeoutMs = 200,
            SenderAddress = "sender@example.com"
        }, null);

        var msg = new EmailMessage
        {
            SmtpConfigurationId = cfg.Id,
            Subject = "Timeout Test",
            TextBody = "Hello",
            Recipients = { new EmailRecipient { Address = "rcpt@example.com" } }
        };

        var result = await deliveryService.SendEmailAsync(msg, queueForBackground: false);
        Assert.Equal(EmailDeliveryStatus.Failed, result.Status);
        Assert.Equal(SmtpErrorCategory.Network, result.DeliveryAttempts.First().ErrorCategory);
    }

    [Fact]
    public async Task T16_And_T25_ConnectionLostAfterData_ReturnsUnknownOutcomeAndDoesNotRetry()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions
        {
            SupportStartTls = false,
            DropConnectionAfterDataTerminator = true
        });
        await using var env = new TestEnvironment();
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();
        var processor = scope.ServiceProvider.GetRequiredService<EmailQueueProcessor>();
        var queue = scope.ServiceProvider.GetRequiredService<IEmailQueue>();

        var cfg = await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "DropAfterDataServer",
            Host = "127.0.0.1",
            Port = server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com"
        }, null);

        var msg = new EmailMessage
        {
            SmtpConfigurationId = cfg.Id,
            Subject = "Drop After DATA",
            TextBody = "Important financial receipt",
            Recipients = { new EmailRecipient { Address = "rcpt@example.com" } }
        };

        await deliveryService.SendEmailAsync(msg, queueForBackground: true);
        await processor.ProcessBatchAsync("worker-test", 10);

        var status = await deliveryService.GetDeliveryStatusAsync(msg.Id);
        Assert.NotNull(status);
        Assert.Equal(EmailDeliveryStatus.UnknownOutcome, status!.Status);
        Assert.Single(status.DeliveryAttempts);
        Assert.Equal(SmtpErrorCategory.UnknownOutcome, status.DeliveryAttempts.First().ErrorCategory);

        // Must be moved to DLQ, NOT scheduled for automatic retry (prevents duplicate delivery!)
        var dlq = await queue.GetDeadLetterMessagesAsync();
        Assert.Contains(dlq, d => d.EmailMessageId == msg.Id);
    }
}

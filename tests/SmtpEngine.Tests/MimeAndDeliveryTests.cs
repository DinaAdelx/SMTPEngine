using System.Text;
using Microsoft.Extensions.DependencyInjection;
using SmtpEngine.Application.Services;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Interfaces;
using SmtpEngine.Infrastructure.Mime;
using SmtpEngine.Tests.Infrastructure;

namespace SmtpEngine.Tests;

public class MimeAndDeliveryTests
{
    [Fact]
    public async Task T08_SuccessfulEmailDelivery()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions { SupportStartTls = false });
        await using var env = new TestEnvironment();
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

        var cfg = await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "Default",
            Host = "127.0.0.1",
            Port = server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "noreply@example.com",
            IsDefault = true
        }, null);

        var msg = new EmailMessage
        {
            Subject = "Hello World",
            TextBody = "Plain text body.\r\n.Line starting with dot.",
            Recipients = { new EmailRecipient { Address = "alice@example.com", Type = RecipientType.To } }
        };

        var result = await deliveryService.SendEmailAsync(msg, queueForBackground: false);

        Assert.Equal(EmailDeliveryStatus.AcceptedByServer, result.Status);
        Assert.Equal(250, result.LastSmtpResponseCode);
        Assert.Single(server.ReceivedMessages);
        var received = server.ReceivedMessages.First();
        Assert.Equal("noreply@example.com", received.MailFrom);
        Assert.Contains("alice@example.com", received.RcptTo);
    }

    [Fact]
    public async Task T09_MultipleRecipients_ToCcBcc()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions { SupportStartTls = false });
        await using var env = new TestEnvironment();
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

        await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "Default",
            Host = "127.0.0.1",
            Port = server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com",
            IsDefault = true
        }, null);

        var msg = new EmailMessage
        {
            Subject = "Multi-recipient",
            TextBody = "Team update",
            Recipients =
            {
                new EmailRecipient { Address = "to1@example.com", Type = RecipientType.To },
                new EmailRecipient { Address = "to2@example.com", Type = RecipientType.To },
                new EmailRecipient { Address = "cc1@example.com", Type = RecipientType.Cc },
                new EmailRecipient { Address = "bcc1@example.com", Type = RecipientType.Bcc }
            }
        };

        var result = await deliveryService.SendEmailAsync(msg, queueForBackground: false);
        Assert.Equal(EmailDeliveryStatus.AcceptedByServer, result.Status);

        var received = server.ReceivedMessages.First();
        Assert.Equal(4, received.RcptTo.Count);
        Assert.Contains("bcc1@example.com", received.RcptTo);
        // BCC must NOT appear in MIME headers
        Assert.DoesNotContain("bcc1@example.com", received.RawData);
        Assert.Contains("To: <to1@example.com>, <to2@example.com>", received.RawData);
        Assert.Contains("Cc: <cc1@example.com>", received.RawData);
    }

    [Fact]
    public async Task T10_HtmlAndPlainTextEmail()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions { SupportStartTls = false });
        await using var env = new TestEnvironment();
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

        await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "Default",
            Host = "127.0.0.1",
            Port = server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com",
            IsDefault = true
        }, null);

        var msg = new EmailMessage
        {
            Subject = "Multipart Alternative",
            TextBody = "Plain version",
            HtmlBody = "<html><body><h1>HTML version</h1></body></html>",
            Recipients = { new EmailRecipient { Address = "user@example.com" } }
        };

        var result = await deliveryService.SendEmailAsync(msg, queueForBackground: false);
        Assert.Equal(EmailDeliveryStatus.AcceptedByServer, result.Status);

        var raw = server.ReceivedMessages.First().RawData;
        Assert.Contains("multipart/alternative", raw);
        Assert.Contains("text/plain", raw);
        Assert.Contains("text/html", raw);
    }

    [Fact]
    public async Task T11_AttachmentAndInlineImageDelivery()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions { SupportStartTls = false });
        await using var env = new TestEnvironment();
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

        await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "Default",
            Host = "127.0.0.1",
            Port = server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com",
            IsDefault = true
        }, null);

        var pdfBytes = Encoding.UTF8.GetBytes("%PDF-1.4 fake pdf content");
        var imgBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        var msg = new EmailMessage
        {
            Subject = "Invoice + Logo",
            TextBody = "See attached",
            HtmlBody = "<p>See attached <img src=\"cid:logo1\"/></p>",
            Recipients = { new EmailRecipient { Address = "customer@example.com" } },
            Attachments =
            {
                new EmailAttachment
                {
                    FileName = "invoice.pdf",
                    ContentType = "application/pdf",
                    Content = pdfBytes,
                    SizeBytes = pdfBytes.Length,
                    IsInline = false
                },
                new EmailAttachment
                {
                    FileName = "logo.png",
                    ContentType = "image/png",
                    Content = imgBytes,
                    SizeBytes = imgBytes.Length,
                    IsInline = true,
                    ContentId = "logo1"
                }
            }
        };

        var result = await deliveryService.SendEmailAsync(msg, queueForBackground: false);
        Assert.Equal(EmailDeliveryStatus.AcceptedByServer, result.Status);

        var raw = server.ReceivedMessages.First().RawData;
        Assert.Contains("multipart/mixed", raw);
        Assert.Contains("multipart/related", raw);
        Assert.Contains("Content-ID: <logo1>", raw);
        Assert.Contains("Content-Disposition: attachment; filename=\"invoice.pdf\"", raw);
        Assert.Contains(Convert.ToBase64String(pdfBytes), raw);
    }

    [Fact]
    public async Task T12_Utf8AndArabicSubjectAndBody()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions { SupportStartTls = false });
        await using var env = new TestEnvironment();
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

        await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "Default",
            Host = "127.0.0.1",
            Port = server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com",
            IsDefault = true
        }, null);

        const string arabicSubject = "تأكيد الطلب رقم ١٢٣٤٥";
        const string arabicBody = "مرحباً بكم في محرك البريد الإلكتروني!";

        var msg = new EmailMessage
        {
            Subject = arabicSubject,
            TextBody = arabicBody,
            Recipients = { new EmailRecipient { Address = "user@example.com", DisplayName = "أحمد محمد" } }
        };

        var result = await deliveryService.SendEmailAsync(msg, queueForBackground: false);
        Assert.Equal(EmailDeliveryStatus.AcceptedByServer, result.Status);

        var raw = server.ReceivedMessages.First().RawData;
        var expectedSubjectEncoded = MimeMessageBuilder.EncodeHeaderValue(arabicSubject);
        Assert.Contains(expectedSubjectEncoded, raw);
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(arabicBody), Base64FormattingOptions.InsertLineBreaks), raw);
    }

    [Fact]
    public async Task T21_HeaderInjectionAttempt_ShouldBeRejected()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions { SupportStartTls = false });
        await using var env = new TestEnvironment();
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

        await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "Default",
            Host = "127.0.0.1",
            Port = server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com",
            IsDefault = true
        }, null);

        var injectedMsg = new EmailMessage
        {
            Subject = "Hello\r\nBcc: attacker@evil.com",
            TextBody = "Test",
            Recipients = { new EmailRecipient { Address = "victim@example.com" } }
        };

        await Assert.ThrowsAsync<ArgumentException>(() =>
            deliveryService.SendEmailAsync(injectedMsg, queueForBackground: false));
        Assert.Empty(server.ReceivedMessages);
    }

    [Fact]
    public async Task T24_MaximumMessageSizeExceeded()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions
        {
            SupportStartTls = false,
            MaxSizeBytes = 500
        });
        await using var env = new TestEnvironment();
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

        await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "SmallLimitServer",
            Host = "127.0.0.1",
            Port = server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com",
            MaxMessageSizeBytes = 1024 * 1024,
            IsDefault = true
        }, null);

        var msg = new EmailMessage
        {
            Subject = "Too Large",
            TextBody = new string('A', 2000),
            Recipients = { new EmailRecipient { Address = "user@example.com" } }
        };

        var result = await deliveryService.SendEmailAsync(msg, queueForBackground: false);
        Assert.Equal(EmailDeliveryStatus.Rejected, result.Status);
        Assert.Equal(552, result.LastSmtpResponseCode);
    }
}

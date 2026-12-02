using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SmtpEngine.Application.Services;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Exceptions;
using SmtpEngine.Domain.Interfaces;
using SmtpEngine.Infrastructure.Mime;
using SmtpEngine.Infrastructure.Persistence;
using SmtpEngine.Infrastructure.Security;
using SmtpEngine.Infrastructure.Smtp;
using SmtpEngine.Tests.Infrastructure;

namespace SmtpEngine.Tests;

public class ImprovementRegressionTests
{
    [Theory]
    [InlineData(SmtpAuthMechanism.Plain)]
    [InlineData(SmtpAuthMechanism.Login)]
    public async Task AuthOverPlaintextConnection_ShouldBeRejectedBeforeSendingCredentials(SmtpAuthMechanism mechanism)
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions
        {
            SupportStartTls = false,
            ExpectedUsername = "user",
            ExpectedPassword = "secret"
        });
        await using var env = new TestEnvironment();
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

        var cfg = await configService.CreateAsync(new SmtpConfiguration
        {
            Name = $"Plaintext-{mechanism}",
            Host = "127.0.0.1",
            Port = server.Port,
            Username = "user",
            TlsMode = TlsMode.None,
            AuthMechanism = mechanism,
            SenderAddress = "sender@example.com"
        }, "secret");

        var msg = new EmailMessage
        {
            SmtpConfigurationId = cfg.Id,
            Subject = "Should Not Auth Over Plaintext",
            TextBody = "Test",
            Recipients = { new EmailRecipient { Address = "rcpt@example.com" } }
        };

        var result = await deliveryService.SendEmailAsync(msg, queueForBackground: false);
        Assert.Equal(EmailDeliveryStatus.Failed, result.Status);
        var attempt = Assert.Single(result.DeliveryAttempts);
        Assert.Equal(SmtpErrorCategory.Configuration, attempt.ErrorCategory);
        Assert.Contains("unencrypted", attempt.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(server.ReceivedMessages);
    }

    [Fact]
    public void CredentialProtector_MissingMasterKey_ShouldFailClosed()
    {
        var previous = Environment.GetEnvironmentVariable("SMTP_ENGINE_MASTER_KEY");
        try
        {
            Environment.SetEnvironmentVariable("SMTP_ENGINE_MASTER_KEY", null);
            Assert.Throws<InvalidOperationException>(() => new AesGcmCredentialProtector(masterKey: null));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SMTP_ENGINE_MASTER_KEY", previous);
        }
    }

    [Fact]
    public void CredentialProtector_KeyVersioning_SupportsRotationAndRejectsWrongKey()
    {
        var key1Protector = new AesGcmCredentialProtector("KeyOne-32Bytes-Long-Secret-1234!", activeKeyId: "k1");
        var encrypted = key1Protector.Protect("MySmtpPassword!");

        // Wrong key without k1 in keyring must fail
        var wrongProtector = new AesGcmCredentialProtector("DifferentKey-32Bytes-Long-9999!", activeKeyId: "k2");
        Assert.ThrowsAny<CryptographicException>(() => wrongProtector.Unprotect(encrypted));

        // Keyring with k2 active and k1 retained for rotation must decrypt cleanly
        var rotatedProtector = new AesGcmCredentialProtector(
            "DifferentKey-32Bytes-Long-9999!",
            activeKeyId: "k2",
            additionalKeys: new Dictionary<string, string> { ["k1"] = "KeyOne-32Bytes-Long-Secret-1234!" });
        Assert.Equal("MySmtpPassword!", rotatedProtector.Unprotect(encrypted));
    }

    [Fact]
    public async Task PartialRcptToAcceptance_ShouldDeliverToAcceptedAndPersistRejected()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions
        {
            SupportStartTls = false,
            RejectRecipients = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bad@example.com" }
        });
        await using var env = new TestEnvironment();
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

        await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "PartialRcptServer",
            Host = "127.0.0.1",
            Port = server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com",
            IsDefault = true
        }, null);

        var msg = new EmailMessage
        {
            Subject = "Partial Delivery",
            TextBody = "Hello team",
            Recipients =
            {
                new EmailRecipient { Address = "good1@example.com", Type = RecipientType.To },
                new EmailRecipient { Address = "bad@example.com", Type = RecipientType.To },
                new EmailRecipient { Address = "good2@example.com", Type = RecipientType.Cc }
            }
        };

        var result = await deliveryService.SendEmailAsync(msg, queueForBackground: false);
        Assert.Equal(EmailDeliveryStatus.PartiallyAccepted, result.Status);
        Assert.Single(server.ReceivedMessages);
        Assert.Equal(2, server.ReceivedMessages.First().RcptTo.Count);
        Assert.DoesNotContain("bad@example.com", server.ReceivedMessages.First().RcptTo);

        var persisted = await deliveryService.GetDeliveryStatusAsync(msg.Id);
        Assert.Equal(EmailDeliveryStatus.AcceptedByServer, persisted!.Recipients.Single(r => r.Address == "good1@example.com").DeliveryOutcome);
        Assert.Equal(EmailDeliveryStatus.AcceptedByServer, persisted.Recipients.Single(r => r.Address == "good2@example.com").DeliveryOutcome);
        var rejected = persisted.Recipients.Single(r => r.Address == "bad@example.com");
        Assert.Equal(EmailDeliveryStatus.Rejected, rejected.DeliveryOutcome);
        Assert.Equal(550, rejected.SmtpResponseCode);
    }

    [Fact]
    public async Task SmtpResponseParser_MismatchedMultilineCode_ShouldThrow()
    {
        var fakeConn = new InMemoryLineConnection(new[]
        {
            "250-First line",
            "500 Mismatched second line"
        });
        var parser = new SmtpResponseParser();
        await Assert.ThrowsAsync<SmtpProtocolException>(() => parser.ReadResponseAsync(fakeConn, 1000));
    }

    [Fact]
    public async Task SmtpUtf8_InternationalizedEnvelope_RejectedWhenUnsupported_AcceptedWhenSupported()
    {
        await using var noUtf8Server = new FakeSmtpServer(new FakeSmtpServerOptions
        {
            SupportStartTls = false,
            SupportSmtpUtf8 = false
        });
        await using var utf8Server = new FakeSmtpServer(new FakeSmtpServerOptions
        {
            SupportStartTls = false,
            SupportSmtpUtf8 = true
        });

        await using var env = new TestEnvironment();
        await using var scope = env.CreateScope();
        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

        var cfgNoUtf8 = await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "NoUtf8",
            Host = "127.0.0.1",
            Port = noUtf8Server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com"
        }, null);

        var cfgUtf8 = await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "WithUtf8",
            Host = "127.0.0.1",
            Port = utf8Server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com"
        }, null);

        var intlMsg1 = new EmailMessage
        {
            SmtpConfigurationId = cfgNoUtf8.Id,
            Subject = "UTF8 Envelope",
            TextBody = "Hi",
            Recipients = { new EmailRecipient { Address = "مستخدم@example.com" } }
        };
        var failRes = await deliveryService.SendEmailAsync(intlMsg1);
        Assert.Equal(EmailDeliveryStatus.Rejected, failRes.Status);
        Assert.Equal(SmtpErrorCategory.Configuration, failRes.DeliveryAttempts.First().ErrorCategory);

        var intlMsg2 = new EmailMessage
        {
            SmtpConfigurationId = cfgUtf8.Id,
            Subject = "UTF8 Envelope",
            TextBody = "Hi",
            Recipients = { new EmailRecipient { Address = "مستخدم@example.com" } }
        };
        var okRes = await deliveryService.SendEmailAsync(intlMsg2);
        Assert.Equal(EmailDeliveryStatus.AcceptedByServer, okRes.Status);
        Assert.Contains("SMTPUTF8", okRes.DeliveryAttempts.First().ProtocolTranscript!);
    }

    [Fact]
    public void MimeMessageBuilder_ProtectedHeaders_AndRfc2231Filenames()
    {
        var builder = new MimeMessageBuilder();
        var blockedMsg = new EmailMessage
        {
            FromAddress = "sender@example.com",
            Subject = "Test",
            TextBody = "Body",
            CustomHeadersJson = JsonSerializer.Serialize(new Dictionary<string, string> { ["From"] = "spoof@evil.com" }),
            Recipients = { new EmailRecipient { Address = "rcpt@example.com" } }
        };
        Assert.Throws<ArgumentException>(() => builder.BuildMimeMessage(blockedMsg));

        var arabicAttachMsg = new EmailMessage
        {
            FromAddress = "sender@example.com",
            FromDisplayName = "Doe, \"Admin\"",
            Subject = "Very long subject " + new string('X', 100),
            TextBody = "Body",
            Recipients = { new EmailRecipient { Address = "rcpt@example.com" } },
            Attachments =
            {
                new EmailAttachment
                {
                    FileName = "تقرير_المبيعات.pdf",
                    ContentType = "application/pdf",
                    Content = Encoding.UTF8.GetBytes("pdf"),
                    SizeBytes = 3
                }
            }
        };

        var raw = Encoding.UTF8.GetString(builder.BuildMimeMessage(arabicAttachMsg));
        Assert.Contains("filename*=UTF-8''", raw);
        Assert.Contains("\"Doe, \\\"Admin\\\"\" <sender@example.com>", raw);
    }

    [Fact]
    public async Task Queue_ExpiredLeaseRecovery_AndOwnerCheckedCompletion()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions { SupportStartTls = false });
        await using var env = new TestEnvironment();
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();
        var queue = scope.ServiceProvider.GetRequiredService<IEmailQueue>();

        await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "LeaseServer",
            Host = "127.0.0.1",
            Port = server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com",
            IsDefault = true
        }, null);

        var msg = new EmailMessage
        {
            Subject = "Lease Test",
            TextBody = "Body",
            Recipients = { new EmailRecipient { Address = "rcpt@example.com" } }
        };
        await deliveryService.SendEmailAsync(msg, queueForBackground: true);

        // Worker-1 claims with a 20ms lease and "crashes"
        var claimed = await queue.ClaimBatchAsync("worker-1", 10, TimeSpan.FromMilliseconds(20));
        Assert.Single(claimed);

        // Another worker cannot complete worker-1's item while it doesn't own it
        Assert.False(await queue.MarkCompletedAsync(claimed[0].Id, "worker-2"));

        // Wait for lease to expire, then worker-2 recovers it
        await Task.Delay(50);
        var recovered = await queue.ClaimBatchAsync("worker-2", 10, TimeSpan.FromMinutes(1));
        Assert.Single(recovered);
        Assert.Equal("worker-2", recovered[0].LockedByWorkerId);
        Assert.True(await queue.MarkCompletedAsync(recovered[0].Id, "worker-2"));
    }

    [Fact]
    public async Task DatabaseRateLimiter_SharedAcrossScopes_EnforcesLimit()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions { SupportStartTls = false });
        await using var env = new TestEnvironment(rateLimitPerMinute: 2);

        Guid cfgId;
        await using (var s1 = env.CreateScope())
        {
            var cfg = await s1.ServiceProvider.GetRequiredService<SmtpConfigurationService>().CreateAsync(new SmtpConfiguration
            {
                Name = "RateLimitCfg",
                Host = "127.0.0.1",
                Port = server.Port,
                TlsMode = TlsMode.None,
                AuthMechanism = SmtpAuthMechanism.None,
                SenderAddress = "sender@example.com",
                IsDefault = true
            }, null);
            cfgId = cfg.Id;

            var svc1 = s1.ServiceProvider.GetRequiredService<IEmailDeliveryService>();
            await svc1.SendEmailAsync(new EmailMessage { SmtpConfigurationId = cfgId, Subject = "1", TextBody = "1", Recipients = { new EmailRecipient { Address = "a@example.com" } } }, queueForBackground: true);
            await svc1.SendEmailAsync(new EmailMessage { SmtpConfigurationId = cfgId, Subject = "2", TextBody = "2", Recipients = { new EmailRecipient { Address = "b@example.com" } } }, queueForBackground: true);
        }

        // Second independent scope/instance shares the same DB rate limit
        await using (var s2 = env.CreateScope())
        {
            var svc2 = s2.ServiceProvider.GetRequiredService<IEmailDeliveryService>();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                svc2.SendEmailAsync(new EmailMessage { SmtpConfigurationId = cfgId, Subject = "3", TextBody = "3", Recipients = { new EmailRecipient { Address = "c@example.com" } } }, queueForBackground: true));
        }
    }

    [Fact]
    public async Task PerformanceBenchmark_ConcurrentThroughputAndConnectionLimits()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions { SupportStartTls = false });
        await using var env = new TestEnvironment(globalMaxConnections: 10);

        Guid cfgId;
        await using (var setup = env.CreateScope())
        {
            var cfg = await setup.ServiceProvider.GetRequiredService<SmtpConfigurationService>().CreateAsync(new SmtpConfiguration
            {
                Name = "ConcurrentPerf",
                Host = "127.0.0.1",
                Port = server.Port,
                TlsMode = TlsMode.None,
                AuthMechanism = SmtpAuthMechanism.None,
                MaxConcurrentConnections = 5,
                SenderAddress = "perf@example.com",
                IsDefault = true
            }, null);
            cfgId = cfg.Id;
        }

        const int totalEmails = 40;
        var sw = Stopwatch.StartNew();
        var tasks = Enumerable.Range(1, totalEmails).Select(async i =>
        {
            await using var s = env.CreateScope();
            var svc = s.ServiceProvider.GetRequiredService<IEmailDeliveryService>();
            var res = await svc.SendEmailAsync(new EmailMessage
            {
                SmtpConfigurationId = cfgId,
                Subject = $"Concurrent {i}",
                TextBody = "Benchmark",
                Recipients = { new EmailRecipient { Address = $"u{i}@example.com" } }
            });
            Assert.Equal(EmailDeliveryStatus.AcceptedByServer, res.Status);
        });

        await Task.WhenAll(tasks);
        sw.Stop();

        Assert.Equal(totalEmails, server.ReceivedMessages.Count);
        Assert.True(server.ConnectionCount < totalEmails, $"Expected connection pooling reuse (<{totalEmails}), got {server.ConnectionCount}");
        Assert.True(sw.ElapsedMilliseconds < 15000, $"40 concurrent emails took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task CancellationAfterData_RecordsUnknownOutcome_AndDoesNotReleaseForRetry()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions
        {
            SupportStartTls = false,
            DelayBeforeDataResponseMs = 500
        });
        await using var env = new TestEnvironment();
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();
        var processor = scope.ServiceProvider.GetRequiredService<EmailQueueProcessor>();
        var queue = scope.ServiceProvider.GetRequiredService<IEmailQueue>();

        await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "SlowDataServer",
            Host = "127.0.0.1",
            Port = server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com",
            IsDefault = true
        }, null);

        var msg = new EmailMessage
        {
            Subject = "Cancel After DATA",
            TextBody = "Payload",
            Recipients = { new EmailRecipient { Address = "rcpt@example.com" } }
        };
        await deliveryService.SendEmailAsync(msg, queueForBackground: true);

        using var cts = new CancellationTokenSource(150);
        await processor.ProcessBatchAsync("worker-cancel", 10, ct: cts.Token);

        var status = await deliveryService.GetDeliveryStatusAsync(msg.Id);
        Assert.Equal(EmailDeliveryStatus.UnknownOutcome, status!.Status);
        // Must be in DLQ, NOT Pending for unsafe retry
        var dlq = await queue.GetDeadLetterMessagesAsync();
        Assert.Contains(dlq, d => d.EmailMessageId == msg.Id);
    }

    [Fact]
    public async Task PartialAcceptance_WithTransientRecipientFailure_RetriesOnlyFailedRecipient()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions
        {
            SupportStartTls = false,
            Transient450Remaining = 1 // 1st RCPT TO succeeds? Wait: server decrements on every RCPT TO!
        });
        // Use a custom server setup: first attempt rejects one recipient with 450, second attempt accepts it
        await using var env = new TestEnvironment(retryBaseDelay: TimeSpan.FromMilliseconds(20));
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();
        var processor = scope.ServiceProvider.GetRequiredService<EmailQueueProcessor>();
        var queue = scope.ServiceProvider.GetRequiredService<IEmailQueue>();

        await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "PartialRetryServer",
            Host = "127.0.0.1",
            Port = server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com",
            IsDefault = true
        }, null);

        var msg = new EmailMessage
        {
            Subject = "Partial Transient",
            TextBody = "Hello",
            Recipients =
            {
                new EmailRecipient { Address = "first@example.com" },
                new EmailRecipient { Address = "second@example.com" }
            }
        };
        await deliveryService.SendEmailAsync(msg, queueForBackground: true);

        // Attempt 1: first@example.com gets 450 (transient), second@example.com gets 250 -> PartiallyAccepted!
        await processor.ProcessBatchAsync("worker-1", 10);
        var after1 = await deliveryService.GetDeliveryStatusAsync(msg.Id);
        Assert.Equal(EmailDeliveryStatus.PartiallyAccepted, after1!.Status);
        Assert.Single(server.ReceivedMessages);
        Assert.Equal(new[] { "second@example.com" }, server.ReceivedMessages.First().RcptTo);

        await Task.Delay(50);

        // Attempt 2: ONLY first@example.com is retried (second@example.com is NOT resent!)
        await processor.ProcessBatchAsync("worker-1", 10);
        var after2 = await deliveryService.GetDeliveryStatusAsync(msg.Id);
        Assert.Equal(EmailDeliveryStatus.AcceptedByServer, after2!.Status);
        Assert.Equal(2, server.ReceivedMessages.Count);

        // Manual retry on a Completed/AcceptedByServer message must be rejected
        Assert.False(await queue.ManualRetryAsync(msg.Id));
    }

    [Fact]
    public async Task DatabaseRateLimiter_ConcurrentRequests_EnforcesAtomicLimit()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions { SupportStartTls = false });
        await using var env = new TestEnvironment(rateLimitPerMinute: 3);

        Guid cfgId;
        await using (var setup = env.CreateScope())
        {
            var cfg = await setup.ServiceProvider.GetRequiredService<SmtpConfigurationService>().CreateAsync(new SmtpConfiguration
            {
                Name = "AtomicRateCfg",
                Host = "127.0.0.1",
                Port = server.Port,
                TlsMode = TlsMode.None,
                AuthMechanism = SmtpAuthMechanism.None,
                SenderAddress = "sender@example.com",
                IsDefault = true
            }, null);
            cfgId = cfg.Id;
        }

        int succeeded = 0;
        int rejected = 0;
        var tasks = Enumerable.Range(1, 8).Select(async i =>
        {
            await using var s = env.CreateScope();
            var svc = s.ServiceProvider.GetRequiredService<IEmailDeliveryService>();
            try
            {
                await svc.SendEmailAsync(new EmailMessage
                {
                    SmtpConfigurationId = cfgId,
                    Subject = $"Atomic {i}",
                    TextBody = "Body",
                    Recipients = { new EmailRecipient { Address = $"u{i}@example.com" } }
                }, queueForBackground: true);
                Interlocked.Increment(ref succeeded);
            }
            catch (InvalidOperationException)
            {
                Interlocked.Increment(ref rejected);
            }
        });

        await Task.WhenAll(tasks);
        Assert.Equal(3, succeeded);
        Assert.Equal(5, rejected);
    }

    private sealed class InMemoryLineConnection : ISmtpConnection
    {
        private readonly Queue<string> _lines;
        public InMemoryLineConnection(IEnumerable<string> lines) => _lines = new Queue<string>(lines);
        public Guid ConnectionId { get; } = Guid.NewGuid();
        public bool IsConnected => true;
        public bool IsTlsActive => false;
        public bool IsAuthenticated { get; set; }
        public DateTime LastUsedAtUtc { get; set; } = DateTime.UtcNow;
        public Domain.Models.SmtpCapabilities Capabilities { get; set; } = new();
        public Task ConnectAsync(string host, int port, int timeoutMs, bool implicitTls, System.Net.Security.RemoteCertificateValidationCallback? certValidator = null, System.Security.Cryptography.X509Certificates.X509RevocationMode revocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.Online, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpgradeToTlsAsync(string targetHost, System.Net.Security.RemoteCertificateValidationCallback? certValidator = null, System.Security.Cryptography.X509Certificates.X509RevocationMode revocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.Online, CancellationToken ct = default) => Task.CompletedTask;
        public Task WriteLineAsync(string line, int timeoutMs, CancellationToken ct = default) => Task.CompletedTask;
        public Task WriteRawAsync(ReadOnlyMemory<byte> data, int timeoutMs, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string?> ReadLineAsync(int timeoutMs, CancellationToken ct = default) => Task.FromResult(_lines.Count > 0 ? _lines.Dequeue() : null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

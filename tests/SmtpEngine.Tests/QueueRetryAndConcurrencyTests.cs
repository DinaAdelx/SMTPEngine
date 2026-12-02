using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SmtpEngine.Application.Services;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Interfaces;
using SmtpEngine.Tests.Infrastructure;

namespace SmtpEngine.Tests;

public class QueueRetryAndConcurrencyTests
{
    [Fact]
    public async Task T13_And_T17_Smtp450Transient_RetryWorkerPicksUpAndSucceeds()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions
        {
            SupportStartTls = false,
            Transient450Remaining = 2 // First 2 attempts fail with 450, 3rd succeeds!
        });
        await using var env = new TestEnvironment(retryBaseDelay: TimeSpan.FromMilliseconds(25));
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();
        var processor = scope.ServiceProvider.GetRequiredService<EmailQueueProcessor>();

        await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "TransientServer",
            Host = "127.0.0.1",
            Port = server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com",
            IsDefault = true
        }, null);

        var msg = new EmailMessage
        {
            Subject = "Retry Test",
            TextBody = "Should succeed on attempt 3",
            Recipients = { new EmailRecipient { Address = "rcpt@example.com" } }
        };

        await deliveryService.SendEmailAsync(msg, queueForBackground: true);

        // Attempt 1 -> 450 (RetryScheduled)
        await processor.ProcessBatchAsync("worker-1", 10);
        var after1 = await deliveryService.GetDeliveryStatusAsync(msg.Id);
        Assert.Equal(EmailDeliveryStatus.Failed, after1!.Status);
        Assert.Equal(450, after1.LastSmtpResponseCode);

        await Task.Delay(60);

        // Attempt 2 -> 450 (RetryScheduled)
        await processor.ProcessBatchAsync("worker-1", 10);
        var after2 = await deliveryService.GetDeliveryStatusAsync(msg.Id);
        Assert.Equal(2, after2!.DeliveryAttempts.Count);

        await Task.Delay(120);

        // Attempt 3 -> 250 OK!
        await processor.ProcessBatchAsync("worker-1", 10);
        var after3 = await deliveryService.GetDeliveryStatusAsync(msg.Id);
        Assert.Equal(EmailDeliveryStatus.AcceptedByServer, after3!.Status);
        Assert.Equal(3, after3.DeliveryAttempts.Count);
        Assert.Single(server.ReceivedMessages);
    }

    [Fact]
    public async Task T14_And_T18_Smtp550Permanent_NotRetriedAutomatically()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions
        {
            SupportStartTls = false,
            ReturnPermanent550 = true
        });
        await using var env = new TestEnvironment(retryBaseDelay: TimeSpan.FromMilliseconds(10));
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();
        var processor = scope.ServiceProvider.GetRequiredService<EmailQueueProcessor>();
        var queue = scope.ServiceProvider.GetRequiredService<IEmailQueue>();

        await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "Reject550Server",
            Host = "127.0.0.1",
            Port = server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com",
            IsDefault = true
        }, null);

        var msg = new EmailMessage
        {
            Subject = "Permanent Fail",
            TextBody = "Invalid user",
            Recipients = { new EmailRecipient { Address = "nobody@example.com" } }
        };

        await deliveryService.SendEmailAsync(msg, queueForBackground: true);
        await processor.ProcessBatchAsync("worker-1", 10);

        // Second poll should process 0 items because it was moved straight to DLQ
        await Task.Delay(50);
        var secondBatch = await processor.ProcessBatchAsync("worker-1", 10);
        Assert.Equal(0, secondBatch);

        var status = await deliveryService.GetDeliveryStatusAsync(msg.Id);
        Assert.Single(status!.DeliveryAttempts);
        Assert.Equal(550, status.DeliveryAttempts.First().SmtpResponseCode);
        Assert.Equal(EmailDeliveryStatus.DeadLettered, status.Status);

        var dlq = await queue.GetDeadLetterMessagesAsync();
        Assert.Single(dlq);
        Assert.Equal(SmtpErrorCategory.Permanent, dlq[0].ErrorCategory);
    }

    [Fact]
    public async Task T19_DuplicateQueueProcessing_PreventedByIdempotencyAndLocking()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions { SupportStartTls = false });
        await using var env = new TestEnvironment();

        Guid cfgId;
        await using (var setupScope = env.CreateScope())
        {
            var configService = setupScope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
            var cfg = await configService.CreateAsync(new SmtpConfiguration
            {
                Name = "Default",
                Host = "127.0.0.1",
                Port = server.Port,
                TlsMode = TlsMode.None,
                AuthMechanism = SmtpAuthMechanism.None,
                SenderAddress = "sender@example.com",
                IsDefault = true
            }, null);
            cfgId = cfg.Id;

            var deliveryService = setupScope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();
            var msg1 = new EmailMessage
            {
                IdempotencyKey = "order-999-confirmation",
                SmtpConfigurationId = cfgId,
                Subject = "Order 999",
                TextBody = "Confirmed",
                Recipients = { new EmailRecipient { Address = "buyer@example.com" } }
            };
            var msg2Duplicate = new EmailMessage
            {
                IdempotencyKey = "order-999-confirmation",
                SmtpConfigurationId = cfgId,
                Subject = "Order 999",
                TextBody = "Confirmed",
                Recipients = { new EmailRecipient { Address = "buyer@example.com" } }
            };

            var r1 = await deliveryService.SendEmailAsync(msg1, queueForBackground: true);
            var r2 = await deliveryService.SendEmailAsync(msg2Duplicate, queueForBackground: true);
            Assert.Equal(r1.Id, r2.Id);
        }

        // Run two workers concurrently claiming the same queue
        var t1 = Task.Run(async () =>
        {
            await using var s = env.CreateScope();
            var p = s.ServiceProvider.GetRequiredService<EmailQueueProcessor>();
            return await p.ProcessBatchAsync("worker-A", 10);
        });
        var t2 = Task.Run(async () =>
        {
            await using var s = env.CreateScope();
            var p = s.ServiceProvider.GetRequiredService<EmailQueueProcessor>();
            return await p.ProcessBatchAsync("worker-B", 10);
        });

        var counts = await Task.WhenAll(t1, t2);
        Assert.Equal(1, counts.Sum());
        Assert.Single(server.ReceivedMessages);
    }

    [Fact]
    public async Task T20_DeadLetterQueueProcessing_AndManualRetry()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions
        {
            SupportStartTls = false,
            Transient450Remaining = 10 // Always 450 until we reset
        });
        await using var env = new TestEnvironment(retryBaseDelay: TimeSpan.FromMilliseconds(10));
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();
        var processor = scope.ServiceProvider.GetRequiredService<EmailQueueProcessor>();
        var queue = scope.ServiceProvider.GetRequiredService<IEmailQueue>();

        await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "DlqServer",
            Host = "127.0.0.1",
            Port = server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com",
            IsDefault = true
        }, null);

        var msg = new EmailMessage
        {
            Subject = "Exhaust Retries",
            TextBody = "Will hit DLQ",
            Recipients = { new EmailRecipient { Address = "user@example.com" } }
        };

        await deliveryService.SendEmailAsync(msg, queueForBackground: true);

        // Exhaust all retries (1 initial + 3 retries = 4 attempts)
        for (int i = 0; i < 4; i++)
        {
            await processor.ProcessBatchAsync("worker-dlq", 10);
            await Task.Delay(100);
        }

        var dlq = await queue.GetDeadLetterMessagesAsync();
        Assert.Single(dlq);
        Assert.Equal(msg.Id, dlq[0].EmailMessageId);

        // Now fix the server (no more 450s) and manually retry from DLQ
        server.Options.Transient450Remaining = 0;
        // Reset internal server counter by using a fresh server or manual retry against a healthy server:
        // Since FakeSmtpServer decremented _transientRemaining down from 10 to 6, let's point to a healthy server or test manual requeue:
        await using var healthyServer = new FakeSmtpServer(new FakeSmtpServerOptions { SupportStartTls = false });
        var cfg = (await configService.GetAllAsync()).First();
        cfg.Port = healthyServer.Port;
        await configService.UpdateAsync(cfg, null);

        var requeued = await queue.ManualRetryAsync(msg.Id);
        Assert.True(requeued);

        await processor.ProcessBatchAsync("worker-dlq", 10);
        var finalStatus = await deliveryService.GetDeliveryStatusAsync(msg.Id);
        Assert.Equal(EmailDeliveryStatus.AcceptedByServer, finalStatus!.Status);
        Assert.Single(healthyServer.ReceivedMessages);
    }

    [Fact]
    public async Task T22_ConcurrentEmailProcessing_MultipleWorkers()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions { SupportStartTls = false });
        await using var env = new TestEnvironment(globalMaxConnections: 10);

        await using (var setup = env.CreateScope())
        {
            var configService = setup.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
            var deliveryService = setup.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

            await configService.CreateAsync(new SmtpConfiguration
            {
                Name = "ConcurrentServer",
                Host = "127.0.0.1",
                Port = server.Port,
                TlsMode = TlsMode.None,
                AuthMechanism = SmtpAuthMechanism.None,
                MaxConcurrentConnections = 5,
                SenderAddress = "sender@example.com",
                IsDefault = true
            }, null);

            var batch = Enumerable.Range(1, 20).Select(i => new EmailMessage
            {
                Subject = $"Concurrent #{i}",
                TextBody = $"Body {i}",
                Recipients = { new EmailRecipient { Address = $"user{i}@example.com" } }
            });

            await deliveryService.SendBulkAsync(batch, queueForBackground: true);
        }

        // 4 workers processing concurrently
        var workers = Enumerable.Range(1, 4).Select(w => Task.Run(async () =>
        {
            int total = 0;
            await using var s = env.CreateScope();
            var processor = s.ServiceProvider.GetRequiredService<EmailQueueProcessor>();
            while (true)
            {
                var count = await processor.ProcessBatchAsync($"worker-{w}", 3);
                if (count == 0) break;
                total += count;
            }
            return total;
        }));

        var processedCounts = await Task.WhenAll(workers);
        Assert.Equal(20, processedCounts.Sum());
        Assert.Equal(20, server.ReceivedMessages.Count);
    }

    [Fact]
    public async Task T23_SmtpConfigurationIsolation()
    {
        await using var serverA = new FakeSmtpServer(new FakeSmtpServerOptions { SupportStartTls = false });
        await using var serverB = new FakeSmtpServer(new FakeSmtpServerOptions { SupportStartTls = false });
        await using var env = new TestEnvironment();
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

        var cfgA = await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "ConfigA",
            Host = "127.0.0.1",
            Port = serverA.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "a@example.com"
        }, null);

        var cfgB = await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "ConfigB",
            Host = "127.0.0.1",
            Port = serverB.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "b@example.com"
        }, null);

        await deliveryService.SendEmailAsync(new EmailMessage
        {
            SmtpConfigurationId = cfgA.Id,
            Subject = "For A",
            TextBody = "Only A",
            Recipients = { new EmailRecipient { Address = "rcptA@example.com" } }
        });

        await deliveryService.SendEmailAsync(new EmailMessage
        {
            SmtpConfigurationId = cfgB.Id,
            Subject = "For B",
            TextBody = "Only B",
            Recipients = { new EmailRecipient { Address = "rcptB@example.com" } }
        });

        Assert.Single(serverA.ReceivedMessages);
        Assert.Equal("a@example.com", serverA.ReceivedMessages.First().MailFrom);
        Assert.Single(serverB.ReceivedMessages);
        Assert.Equal("b@example.com", serverB.ReceivedMessages.First().MailFrom);
    }

    [Fact]
    public async Task PerformanceBenchmark_ConnectionReuseThroughput()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions { SupportStartTls = false });
        await using var env = new TestEnvironment();
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

        await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "PerfServer",
            Host = "127.0.0.1",
            Port = server.Port,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            MaxConcurrentConnections = 5,
            SenderAddress = "perf@example.com",
            IsDefault = true
        }, null);

        const int messageCount = 50;
        var sw = Stopwatch.StartNew();

        for (int i = 0; i < messageCount; i++)
        {
            var res = await deliveryService.SendEmailAsync(new EmailMessage
            {
                Subject = $"Perf {i}",
                TextBody = "Benchmark payload",
                Recipients = { new EmailRecipient { Address = $"u{i}@example.com" } }
            });
            Assert.Equal(EmailDeliveryStatus.AcceptedByServer, res.Status);
        }

        sw.Stop();
        Assert.Equal(messageCount, server.ReceivedMessages.Count);
        // With connection pooling, 50 sequential sends should reuse far fewer than 50 TCP connections!
        Assert.True(server.ConnectionCount < messageCount, $"Expected connection reuse (<50 connections), got {server.ConnectionCount}");
        Assert.True(sw.ElapsedMilliseconds < 15000, $"50 emails took {sw.ElapsedMilliseconds}ms");
    }

    [SkippableFact]
    public async Task RealSmtpProvider_WhenConfiguredViaEnvironment_DeliversEmail()
    {
        var host = Environment.GetEnvironmentVariable("SMTP_TEST_HOST");
        var portStr = Environment.GetEnvironmentVariable("SMTP_TEST_PORT");
        var user = Environment.GetEnvironmentVariable("SMTP_TEST_USER");
        var pass = Environment.GetEnvironmentVariable("SMTP_TEST_PASS");
        var to = Environment.GetEnvironmentVariable("SMTP_TEST_TO");

        Skip.If(
            string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(to),
            "SMTP_TEST_HOST and SMTP_TEST_TO environment variables are not configured.");

        int port = int.TryParse(portStr, out var p) ? p : 587;
        await using var env = new TestEnvironment();
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<IEmailDeliveryService>();

        var cfg = await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "RealProviderTest",
            Host = host,
            Port = port,
            Username = user,
            TlsMode = port == 465 ? TlsMode.ImplicitTls : TlsMode.StartTls,
            AuthMechanism = string.IsNullOrEmpty(user) ? SmtpAuthMechanism.None : SmtpAuthMechanism.Login,
            SenderAddress = user ?? "test@example.com",
            IsDefault = true
        }, pass);

        var result = await deliveryService.SendEmailAsync(new EmailMessage
        {
            SmtpConfigurationId = cfg.Id,
            Subject = "SmtpEngine Real Provider Integration Test",
            TextBody = "Sent from SmtpEngine without MailKit.",
            Recipients = { new EmailRecipient { Address = to } }
        });

        Assert.Equal(EmailDeliveryStatus.AcceptedByServer, result.Status);
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using SmtpEngine.API.Contracts;
using SmtpEngine.Application.Policies;
using SmtpEngine.Application.Services;
using SmtpEngine.Application.Validation;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Interfaces;
using SmtpEngine.Domain.Models;
using SmtpEngine.Infrastructure.Persistence;
using SmtpEngine.Tests.Infrastructure;

namespace SmtpEngine.Tests;

public class SecurityAndReliabilityTests
{
    [Fact]
    public async Task BootstrapAdmin_ConcurrentRequests_OnlyOneSucceeds_AndCannotBeReused()
    {
        await using var factory = new IsolatedApiFactory();
        using var c1 = factory.CreateClient();
        using var c2 = factory.CreateClient();

        // Public registration never grants Admin
        var publicReg = await c1.PostAsJsonAsync("/api/auth/register", new RegisterRequest(
            "public@example.com", "Public User", "PublicPass123!"));
        Assert.Equal(HttpStatusCode.OK, publicReg.StatusCode);
        var publicAuth = await publicReg.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.Equal("User", publicAuth!.User.Role);

        // Simultaneous bootstrap-admin requests
        var t1 = c1.PostAsJsonAsync("/api/auth/bootstrap-admin", new BootstrapAdminRequest(
            "admin1@example.com", "Admin 1", "AdminPass123!", "Bootstrap-Secret-Token!"));
        var t2 = c2.PostAsJsonAsync("/api/auth/bootstrap-admin", new BootstrapAdminRequest(
            "admin2@example.com", "Admin 2", "AdminPass123!", "Bootstrap-Secret-Token!"));

        var responses = await Task.WhenAll(t1, t2);
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);

        // Reusing bootstrap-admin after setup fails
        var reuse = await c1.PostAsJsonAsync("/api/auth/bootstrap-admin", new BootstrapAdminRequest(
            "admin3@example.com", "Admin 3", "AdminPass123!", "Bootstrap-Secret-Token!"));
        Assert.Equal(HttpStatusCode.Conflict, reuse.StatusCode);
    }

    [Fact]
    public async Task ApiOwnershipAndRoleAuthorization_EnforcesCrossUserIsolation()
    {
        await using var server = new FakeSmtpServer(new FakeSmtpServerOptions { SupportStartTls = false });
        await using var factory = new IsolatedApiFactory();
        using var adminClient = factory.CreateClient();
        using var userAClient = factory.CreateClient();
        using var userBClient = factory.CreateClient();

        // Bootstrap Admin and create a shared SMTP config
        var bootResp = await adminClient.PostAsJsonAsync("/api/auth/bootstrap-admin", new BootstrapAdminRequest(
            "admin@example.com", "Admin", "AdminPass123!", "Bootstrap-Secret-Token!"));
        var adminAuth = await bootResp.Content.ReadFromJsonAsync<AuthResponse>();
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminAuth!.AccessToken);

        var cfgResp = await adminClient.PostAsJsonAsync("/api/configurations", new CreateSmtpConfigRequest(
            "SharedDev", "127.0.0.1", server.Port, null, null, TlsMode.None, SmtpAuthMechanism.None,
            5000, 5000, "sender@example.com", "Sender", 10_000_000, 5, true, true));
        Assert.Equal(HttpStatusCode.Created, cfgResp.StatusCode);

        // Register User A and User B
        var regA = await userAClient.PostAsJsonAsync("/api/auth/register", new RegisterRequest("usera@example.com", "User A", "UserAPass123!"));
        var authA = await regA.Content.ReadFromJsonAsync<AuthResponse>();
        userAClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authA!.AccessToken);

        var regB = await userBClient.PostAsJsonAsync("/api/auth/register", new RegisterRequest("userb@example.com", "User B", "UserBPass123!"));
        var authB = await regB.Content.ReadFromJsonAsync<AuthResponse>();
        userBClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authB!.AccessToken);

        // User B sends a queued email
        var sendB = await userBClient.PostAsJsonAsync("/api/emails/send", new
        {
            subject = "User B Secret",
            textBody = "Private",
            recipients = new[] { new { address = "rcpt@example.com", type = 0 } },
            queueForBackground = true
        });
        Assert.Equal(HttpStatusCode.OK, sendB.StatusCode);
        var msgB = await sendB.Content.ReadFromJsonAsync<EmailStatusResponse>();

        // User A cannot see User B's email status (404 NotFound, no existence leak)
        var statusAB = await userAClient.GetAsync($"/api/emails/{msgB!.Id}/status");
        Assert.Equal(HttpStatusCode.NotFound, statusAB.StatusCode);

        // User A cannot see User B's queue items
        var queueA = await userAClient.GetFromJsonAsync<List<EmailQueueItem>>("/api/queue");
        Assert.DoesNotContain(queueA!, q => q.EmailMessageId == msgB.Id);

        // Ordinary User A cannot perform admin queue operations or monitoring (403 Forbidden)
        var retryForbidden = await userAClient.PostAsync($"/api/queue/{msgB.Id}/retry", null);
        Assert.Equal(HttpStatusCode.Forbidden, retryForbidden.StatusCode);

        var monitorForbidden = await userAClient.GetAsync("/api/monitoring/summary");
        Assert.Equal(HttpStatusCode.Forbidden, monitorForbidden.StatusCode);

        // Promote User A to Operator; Operator CAN access monitoring and queue operations
        var promoteResp = await adminClient.PostAsJsonAsync($"/api/auth/users/{authA.User.Id}/role", new ChangeRoleRequest("Operator"));
        Assert.Equal(HttpStatusCode.OK, promoteResp.StatusCode);

        var loginA2 = await userAClient.PostAsJsonAsync("/api/auth/login", new LoginRequest("usera@example.com", "UserAPass123!"));
        var authA2 = await loginA2.Content.ReadFromJsonAsync<AuthResponse>();
        userAClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authA2!.AccessToken);

        var monitorOk = await userAClient.GetAsync("/api/monitoring/summary");
        Assert.Equal(HttpStatusCode.OK, monitorOk.StatusCode);
    }

    [Fact]
    public async Task ApiInputValidation_MalformedBase64_UnsafeFilename_AndBulkLimits_Return400()
    {
        await using var factory = new IsolatedApiFactory();
        using var client = factory.CreateClient();

        var reg = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest("val@example.com", "Validator", "ValidPass123!"));
        var auth = await reg.Content.ReadFromJsonAsync<AuthResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);

        // 1. Malformed Base64 attachment
        var badBase64 = await client.PostAsJsonAsync("/api/emails/send", new
        {
            subject = "Bad Base64",
            textBody = "Body",
            recipients = new[] { new { address = "r@example.com", type = 0 } },
            attachments = new[] { new { fileName = "doc.txt", contentType = "text/plain", base64Content = "not-valid-base64!!!" } }
        });
        Assert.Equal(HttpStatusCode.BadRequest, badBase64.StatusCode);

        // 2. Bulk batch size > 100
        var oversizedBulk = new
        {
            messages = Enumerable.Range(1, 101).Select(i => new
            {
                subject = $"M{i}",
                textBody = "Body",
                recipients = new[] { new { address = "r@example.com", type = 0 } }
            }).ToList()
        };
        var bulkResp = await client.PostAsJsonAsync("/api/emails/send-bulk", oversizedBulk);
        Assert.Equal(HttpStatusCode.BadRequest, bulkResp.StatusCode);

        // 3. Unsafe filename validation
        var validator = new EmailSecurityValidator();
        var unsafeMsg = new EmailMessage
        {
            FromAddress = "a@b.com",
            Subject = "Test",
            TextBody = "Body",
            Recipients = { new EmailRecipient { Address = "c@d.com" } },
            Attachments =
            {
                new EmailAttachment
                {
                    FileName = "../../etc/passwd",
                    ContentType = "text/plain",
                    Content = new byte[] { 1, 2, 3 }
                }
            }
        };
        Assert.Throws<ArgumentException>(() => validator.ValidateEmailMessage(unsafeMsg));
    }

    [Fact]
    public async Task QueueProcessor_WhenLeaseLostOrTransitionFails_AbortsAndAudits()
    {
        await using var env = new TestEnvironment();
        await using var scope = env.CreateScope();

        var configService = scope.ServiceProvider.GetRequiredService<SmtpConfigurationService>();
        var deliveryRepo = scope.ServiceProvider.GetRequiredService<IEmailDeliveryRepository>();
        var deliveryService = scope.ServiceProvider.GetRequiredService<EmailDeliveryService>();
        var db = scope.ServiceProvider.GetRequiredService<SmtpEngineDbContext>();

        var cfg = await configService.CreateAsync(new SmtpConfiguration
        {
            Name = "StubCfg",
            Host = "127.0.0.1",
            Port = 25,
            TlsMode = TlsMode.None,
            AuthMechanism = SmtpAuthMechanism.None,
            SenderAddress = "sender@example.com",
            IsDefault = true
        }, null);

        var msg = new EmailMessage
        {
            SmtpConfigurationId = cfg.Id,
            FromAddress = "sender@example.com",
            Subject = "Ownership Loss",
            TextBody = "Body",
            Recipients = { new EmailRecipient { Address = "r@example.com" } }
        };
        await deliveryRepo.AddMessageAsync(msg);

        var fakeQueue = new OwnershipLosingQueue(msg, cfg.Id);
        var processor = new EmailQueueProcessor(
            fakeQueue,
            scope.ServiceProvider.GetRequiredService<ISmtpConfigurationRepository>(),
            deliveryRepo,
            deliveryService,
            new ExponentialBackoffRetryPolicy(),
            NullLogger<EmailQueueProcessor>.Instance);

        await processor.ProcessBatchAsync("worker-lost", 1, TimeSpan.FromMinutes(1));

        // Transition failure must be recorded in EmailAuditLogs
        var audit = await db.EmailAuditLogs.FirstOrDefaultAsync(a => a.EventType == "QueueStateTransitionFailed");
        Assert.NotNull(audit);
    }

    private sealed class OwnershipLosingQueue : IEmailQueue
    {
        private readonly EmailMessage _msg;
        private readonly Guid _cfgId;
        public OwnershipLosingQueue(EmailMessage msg, Guid cfgId) { _msg = msg; _cfgId = cfgId; }

        public Task EnqueueAsync(EmailMessage message, Guid smtpConfigurationId, int maxRetries = 3, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<EmailQueueItem>> ClaimBatchAsync(string workerId, int batchSize, TimeSpan lockDuration, CancellationToken ct = default)
        {
            IReadOnlyList<EmailQueueItem> list = new[]
            {
                new EmailQueueItem { Id = Guid.NewGuid(), EmailMessageId = _msg.Id, EmailMessage = _msg, SmtpConfigurationId = _cfgId, Status = QueueItemStatus.Processing, LockedByWorkerId = workerId }
            };
            return Task.FromResult(list);
        }
        public Task<bool> MarkCompletedAsync(Guid queueItemId, string workerId, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> ScheduleRetryAsync(Guid queueItemId, string workerId, DateTime nextAttemptAtUtc, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> MoveToDeadLetterAsync(Guid queueItemId, string workerId, DeadLetterMessage deadLetter, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> ReleaseClaimAsync(Guid queueItemId, string workerId, DateTime? nextAttemptAtUtc = null, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> RenewLeaseAsync(Guid queueItemId, string workerId, TimeSpan extension, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> ManualRetryAsync(Guid emailMessageId, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> CancelAsync(Guid emailMessageId, CancellationToken ct = default) => Task.FromResult(false);
        public Task<IReadOnlyList<EmailQueueItem>> GetQueueItemsAsync(QueueItemStatus? status = null, Guid? ownerUserId = null, int take = 100, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<EmailQueueItem>>(Array.Empty<EmailQueueItem>());
        public Task<IReadOnlyList<DeadLetterMessage>> GetDeadLetterMessagesAsync(Guid? ownerUserId = null, int take = 100, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DeadLetterMessage>>(Array.Empty<DeadLetterMessage>());
    }

    private sealed class IsolatedApiFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbName = $"SmtpEngineSecTest_{Guid.NewGuid():N}";

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Encryption:MasterKey"] = "Test-Master-Key-At-Least-32-Bytes!!",
                    ["Jwt:Key"] = "Test-Jwt-Signing-Key-At-Least-32-Bytes-Long!!",
                    ["Jwt:Issuer"] = "SmtpEngine",
                    ["Jwt:Audience"] = "SmtpEngine.Clients",
                    ["Auth:BootstrapToken"] = "Bootstrap-Secret-Token!"
                });
            });

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<SmtpEngineDbContext>>();
                services.AddDbContext<SmtpEngineDbContext>(options => options.UseInMemoryDatabase(_dbName));
            });
        }
    }
}

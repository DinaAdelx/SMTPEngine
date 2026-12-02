using Microsoft.Extensions.Logging;
using SmtpEngine.Application.Validation;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Interfaces;
using SmtpEngine.Domain.Models;

namespace SmtpEngine.Application.Services;

public sealed class EmailDeliveryService : IEmailDeliveryService
{
    private readonly ISmtpConfigurationRepository _configRepo;
    private readonly IEmailDeliveryRepository _deliveryRepo;
    private readonly IEmailQueue _emailQueue;
    private readonly IMimeMessageBuilder _mimeBuilder;
    private readonly ISmtpClient _smtpClient;
    private readonly ICredentialProtector _credentialProtector;
    private readonly EmailSecurityValidator _validator;
    private readonly IRateLimiter _rateLimiter;
    private readonly ILogger<EmailDeliveryService> _logger;

    public EmailDeliveryService(
        ISmtpConfigurationRepository configRepo,
        IEmailDeliveryRepository deliveryRepo,
        IEmailQueue emailQueue,
        IMimeMessageBuilder mimeBuilder,
        ISmtpClient smtpClient,
        ICredentialProtector credentialProtector,
        EmailSecurityValidator validator,
        IRateLimiter rateLimiter,
        ILogger<EmailDeliveryService> logger)
    {
        _configRepo = configRepo;
        _deliveryRepo = deliveryRepo;
        _emailQueue = emailQueue;
        _mimeBuilder = mimeBuilder;
        _smtpClient = smtpClient;
        _credentialProtector = credentialProtector;
        _validator = validator;
        _rateLimiter = rateLimiter;
        _logger = logger;
    }

    public async Task<EmailMessage> SendEmailAsync(EmailMessage message, bool queueForBackground = false, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(message.IdempotencyKey))
        {
            var existing = await _deliveryRepo.GetByIdempotencyKeyAsync(message.IdempotencyKey, ct);
            if (existing != null)
            {
                _logger.LogInformation("Idempotent hit for key {IdempotencyKey}; returning existing message {MessageId}.", message.IdempotencyKey, existing.Id);
                return existing;
            }
        }

        var config = await ResolveConfigurationAsync(message.SmtpConfigurationId, ct);
        if (string.IsNullOrWhiteSpace(message.FromAddress))
        {
            message.FromAddress = config.SenderAddress;
            message.FromDisplayName ??= config.SenderDisplayName;
        }
        message.SmtpConfigurationId = config.Id;

        _validator.ValidateEmailMessage(message);
        await _rateLimiter.EnsureWithinLimitAsync(config.Id, ct);

        message.Status = EmailDeliveryStatus.Queued;
        message.CreatedAtUtc = DateTime.UtcNow;
        message.UpdatedAtUtc = DateTime.UtcNow;

        await _deliveryRepo.AddMessageAsync(message, ct);
        await _deliveryRepo.AddAuditLogAsync(new EmailAuditLog
        {
            EventType = "EmailSubmitted",
            EntityType = nameof(EmailMessage),
            EntityId = message.Id.ToString(),
            Details = $"Submitted email to {message.Recipients.Count} recipient(s) via config '{config.Name}' (queued={queueForBackground})."
        }, ct);

        if (queueForBackground)
        {
            await _emailQueue.EnqueueAsync(message, config.Id, maxRetries: 3, ct);
            return message;
        }

        await ExecuteDeliveryAttemptAsync(message, config, attemptNumber: 1, ct);
        return message;
    }

    public async Task<IReadOnlyList<EmailMessage>> SendBulkAsync(IEnumerable<EmailMessage> messages, bool queueForBackground = true, CancellationToken ct = default)
    {
        var results = new List<EmailMessage>();
        foreach (var msg in messages)
        {
            results.Add(await SendEmailAsync(msg, queueForBackground, ct));
        }
        return results;
    }

    public async Task<SmtpDeliveryResult> ExecuteDeliveryAttemptAsync(
        EmailMessage message,
        SmtpConfiguration config,
        int attemptNumber,
        CancellationToken ct = default)
    {
        var startedAt = DateTime.UtcNow;
        message.Status = EmailDeliveryStatus.Processing;
        await _deliveryRepo.UpdateMessageAsync(message, ct);

        SmtpDeliveryResult result;
        try
        {
            var rawMime = _mimeBuilder.BuildMimeMessage(message);
            // Only send to recipients not already accepted (safe partial-failure retry)
            var envelopeRecipients = message.Recipients
                .Where(r => r.DeliveryOutcome != EmailDeliveryStatus.AcceptedByServer)
                .Select(r => r.Address)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (envelopeRecipients.Count == 0)
            {
                envelopeRecipients = message.Recipients
                    .Select(r => r.Address)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            var plainPassword = string.IsNullOrEmpty(config.EncryptedPassword)
                ? null
                : _credentialProtector.Unprotect(config.EncryptedPassword);

            result = await _smtpClient.SendAsync(config, plainPassword, message.FromAddress, envelopeRecipients, rawMime, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            result = new SmtpDeliveryResult
            {
                Outcome = EmailDeliveryStatus.Failed,
                ErrorCategory = SmtpErrorCategory.Configuration,
                ErrorMessage = ex.Message
            };
        }

        // Persist per-recipient outcomes
        var now = DateTime.UtcNow;
        if (result.RecipientResults.Count > 0)
        {
            var byAddress = result.RecipientResults.ToDictionary(r => r.Address, StringComparer.OrdinalIgnoreCase);
            foreach (var recipient in message.Recipients)
            {
                if (byAddress.TryGetValue(recipient.Address, out var rr))
                {
                    recipient.DeliveryOutcome = rr.Accepted
                        ? (result.Outcome is EmailDeliveryStatus.AcceptedByServer or EmailDeliveryStatus.PartiallyAccepted
                            ? EmailDeliveryStatus.AcceptedByServer
                            : result.Outcome)
                        : (rr.ErrorCategory == SmtpErrorCategory.Permanent
                            ? EmailDeliveryStatus.Rejected
                            : EmailDeliveryStatus.Failed);
                    recipient.SmtpResponseCode = rr.ResponseCode;
                    recipient.SmtpResponseMessage = rr.ResponseMessage;
                    recipient.LastAttemptAtUtc = now;
                }
            }
        }

        var attempt = new EmailDeliveryAttempt
        {
            EmailMessageId = message.Id,
            SmtpConfigurationId = config.Id,
            AttemptNumber = attemptNumber,
            StartedAtUtc = startedAt,
            CompletedAtUtc = DateTime.UtcNow,
            DurationMs = result.DurationMs,
            Outcome = result.Outcome,
            ErrorCategory = result.ErrorCategory,
            SmtpResponseCode = result.ResponseCode,
            SmtpResponseMessage = result.ResponseMessage,
            ErrorMessage = result.ErrorMessage,
            ProtocolTranscript = result.ProtocolTranscript
        };

        await _deliveryRepo.AddAttemptAsync(attempt, CancellationToken.None);

        message.Status = result.Outcome;
        message.LastSmtpResponseCode = result.ResponseCode;
        message.LastSmtpResponseMessage = result.ResponseMessage ?? result.ErrorMessage;
        if (result.Outcome == EmailDeliveryStatus.AcceptedByServer)
        {
            message.AcceptedAtUtc = DateTime.UtcNow;
        }
        await _deliveryRepo.UpdateMessageAsync(message, CancellationToken.None);

        await _deliveryRepo.AddAuditLogAsync(new EmailAuditLog
        {
            EventType = "EmailDeliveryAttempted",
            EntityType = nameof(EmailMessage),
            EntityId = message.Id.ToString(),
            Details = $"Attempt #{attemptNumber} outcome={result.Outcome}, category={result.ErrorCategory}, code={result.ResponseCode}."
        }, CancellationToken.None);

        return result;
    }

    public async Task<SmtpValidationResult> ValidateSmtpConfigurationAsync(Guid configurationId, CancellationToken ct = default)
    {
        var config = await _configRepo.GetByIdAsync(configurationId, ct)
            ?? throw new KeyNotFoundException($"SMTP configuration {configurationId} not found.");

        var plainPassword = string.IsNullOrEmpty(config.EncryptedPassword)
            ? null
            : _credentialProtector.Unprotect(config.EncryptedPassword);

        var result = await _smtpClient.ValidateConnectionAsync(config, plainPassword, ct);

        await _deliveryRepo.AddAuditLogAsync(new EmailAuditLog
        {
            EventType = "SmtpConfigValidated",
            EntityType = nameof(SmtpConfiguration),
            EntityId = config.Id.ToString(),
            Details = $"Validation isValid={result.IsValid}: {result.Message}"
        }, ct);

        return result;
    }

    public Task<EmailMessage?> GetDeliveryStatusAsync(Guid messageId, CancellationToken ct = default) =>
        _deliveryRepo.GetByIdAsync(messageId, ct);

    private async Task<SmtpConfiguration> ResolveConfigurationAsync(Guid? configurationId, CancellationToken ct)
    {
        var config = configurationId.HasValue
            ? await _configRepo.GetByIdAsync(configurationId.Value, ct)
            : await _configRepo.GetDefaultAsync(ct);

        if (config == null)
            throw new InvalidOperationException("No enabled SMTP configuration found.");
        if (!config.IsEnabled)
            throw new InvalidOperationException($"SMTP configuration '{config.Name}' is disabled.");

        return config;
    }
}
